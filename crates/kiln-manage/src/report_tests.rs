//! Tests of `report`: the redaction, each finding (a fixture that triggers it and one that does not), broken installs,
//! size bounds. Fixtures are built by hand under the temp dir; the fake player is `frostling` on `frost-desk`.

use super::*;
use crate::game::PathMode;
use std::path::{Path, PathBuf};

const HOME: &str = "/var/home/frostling";

fn red(root: &Path) -> Redactor {
    let mut r = Redactor::new(Some(HOME), Some("frostling"), Some("frost-desk"));
    r.add_home(&root.to_string_lossy());
    r
}

// ---------------------------------------------------------------- redaction

#[test]
fn redacts_linux_wine_and_windows_paths() {
    let r = Redactor::new(Some(HOME), Some("frostling"), Some("frost-desk"));
    assert_eq!(redact("/var/home/frostling/.local/share/kiln/x", &r), "<home>/.local/share/kiln/x");
    assert_eq!(redact("file:///var/home/frostling/a", &r), "file:<home>/a", "the leading slashes belong to the path");
    assert_eq!(redact(r"Z:\var\home\frostling\.local\share\kiln", &r), r"<home>\.local\share\kiln");
    assert_eq!(redact(r"z:/VAR/home/Frostling/x", &r), "<home>/x");
    // inside JSON the backslashes are doubled
    assert_eq!(redact(r#""configDir": "Z:\\var\\home\\frostling\\.local""#, &r), r#""configDir": "<home>\\.local""#);
    // a different home that merely starts the same is not the home (the name inside it still goes)
    assert_eq!(redact("/var/home/frostlingx/a", &r), "/var/home/<user>x/a");
    let w = Redactor::new(Some(r"C:\Users\Frostling"), Some("Frostling"), None);
    assert_eq!(redact(r"c:/users/frostling/AppData/Local/Kiln", &w), "<home>/AppData/Local/Kiln");
    assert_eq!(redact(r"\\?\C:\Users\Frostling\Saved Games", &w), r"\\?\<home>\Saved Games");
    assert_eq!(redact(r#""C:\\Users\\FROSTLING\\x""#, &w), r#""<home>\\x""#);
    assert_eq!(redact(r"C:\Users\FROSTL~1\x", &w), r"C:\Users\FROSTL~1\x", "8.3 names that cut the name are out of reach");
}

#[test]
fn redacts_bare_names_ids_and_ips() {
    let r = Redactor::new(Some(HOME), Some("frostling"), Some("frost-desk"));
    assert_eq!(redact("frostling's mod on FROST-DESK.local", &r), "<user>'s mod on <host>.local");
    assert_eq!(redact(r"C:\users\Frostling\AppData", &r), r"C:\users\<user>\AppData", "Wine's own user folder");
    assert_eq!(redact("player 76561198000000001 joined", &r), "player <steamid> joined");
    assert_eq!(redact(r"Steam\userdata\12345678\config", &r), r"Steam\userdata\<steamid>\config");
    assert_eq!(redact("[U:1:12345678]", &r), "[U:1:<steamid>]");
    assert_eq!(redact("join 203.0.113.7:15636 and 192.168.1.20", &r), "join <ip>:15636 and <ip>");
    assert_eq!(redact("lab 127.0.0.1:26090, bind 0.0.0.0", &r), "lab 127.0.0.1:26090, bind 0.0.0.0");
    // version numbers are no addresses
    for keep in ["Windows 10.0.22631", "1.2.3.4.5", "v1.2.3.4", "0.2.0-dev.21", "build 26430253", "300.1.1.1"] {
        assert_eq!(redact(keep, &r), keep);
    }
    // a short name only as a word, a common one never outside the home folder
    let s = Redactor::new(None, Some("al"), None);
    assert_eq!(redact("also al and Al.", &s), "also <user> and <user>.");
    let c = Redactor::new(Some("/home/user"), Some("user"), None);
    assert_eq!(redact("/home/user/x steamuser kiln.log user", &c), "<home>/x steamuser kiln.log user");
}

#[test]
fn redacts_secret_json_fields() {
    let mut v = serde_json::json!({
        "admin": {"token": "s3cr3t", "port": 8787}, "host": {"threads": 2}, "author": "me",
        "server": {"name": "Ember Isles", "address": "203.0.113.7:15636", "id": "srv-1"},
        "modpack": {"url": "https://example.org/p.zip?k=1"}, "rcon_password": 1234, "list": [{"apiKey": "x"}],
    });
    redact_json(&mut v);
    assert_eq!(v["admin"]["token"], "<redacted>");
    assert_eq!(v["admin"]["port"], 8787);
    assert_eq!(v["host"]["threads"], 2);
    assert_eq!(v["author"], "me");
    assert_eq!(v["server"]["name"], "Ember Isles");
    assert_eq!(v["server"]["address"], "<redacted>");
    assert_eq!(v["modpack"]["url"], "<redacted>");
    assert_eq!(v["rcon_password"], "<redacted>");
    assert_eq!(v["list"][0]["apiKey"], "<redacted>");
    // a file that does not parse keeps the key, loses the value
    let t = redact_json_lines("{\n  \"name\": \"a\",\n  \"token\": \"abc\",\n  \"x\": {\"password\": \"p\"\n");
    assert!(!t.contains("abc") && !t.contains("\"p\""), "{t}");
    assert!(t.contains("\"name\": \"a\"") && t.contains("\"token\": \"<redacted>\","), "{t}");
}

#[test]
fn redacts_other_players_names_in_kiln_and_shroudlink_lines() {
    let r = Redactor::new(Some(HOME), Some("frostling"), Some("frost-desk"));
    let cases = [
        ("[I 22:31:42.935] [service:kiln-players.dll] players: joined slot 1 entity 7 'Brim Wyn' (steam 76561198000000002, admin 0, perms 0x1) [event 2]",
         "[I 22:31:42.935] [service:kiln-players.dll] players: joined slot 1 entity 7 '<player>' (steam <steamid>, admin 0, perms 0x1) [event 2]"),
        ("[I 22:31:36.187] [kiln] net: Brim (0x81) joined with Kiln 0.2.0-dev.29.19: 6 mod(s), 13 shared channel(s)",
         "[I 22:31:36.187] [kiln] net: <player> (0x81) joined with Kiln 0.2.0-dev.29.19: 6 mod(s), 13 shared channel(s)"),
        ("[I 1] [kiln] net: peer Al (0x82) left (in game)", "[I 1] [kiln] net: peer <player> (0x82) left (in game)"),
        ("[W 1] [kiln] net: kicking Mia (0x83) by admin: spam", "[W 1] [kiln] net: kicking <player> (0x83) by admin: spam"),
        ("[W 1] [kiln] net: refusing Mia (Kiln 0.2.0-dev.20): too old", "[W 1] [kiln] net: refusing <player> (Kiln 0.2.0-dev.20): too old"),
        ("[I 1] [kiln] net: peer Mia said bye", "[I 1] [kiln] net: peer <player> said bye"),
        ("[W 1] [kiln] net: peer Mia: dropped frame (late); 1 dropped so far", "[W 1] [kiln] net: peer <player>: dropped frame (late); 1 dropped so far"),
        ("[I 1] [kiln] net: config state 0a0b0c0d (3 config(s)) sent to Mia", "[I 1] [kiln] net: config state 0a0b0c0d (3 config(s)) sent to <player>"),
        ("[W 1] [kiln] Kiln.Saves: Mia has no character id on this build: x", "[W 1] [kiln] Kiln.Saves: <player> has no character id on this build: x"),
        ("[1794424596] shroudlink: client 2eaa65d2d4c437f9 is Ember Fox", "[1794424596] shroudlink: client 2eaa65d2d4c437f9 is <player>"),
        ("[1] world: client 2eaa65d2d4c437f9 is player 1 (the only unmatched one) (Ember Fox)",
         "[1] world: client 2eaa65d2d4c437f9 is player 1 (the only unmatched one) (<player>)"),
        ("[1] world: client 2eaa65d2d4c437f9 is player 2 (Mia)", "[1] world: client 2eaa65d2d4c437f9 is player 2 (<player>)"),
    ];
    for (raw, want) in cases {
        assert_eq!(redact(raw, &r), want);
    }
    // lines that name no player stay as they are
    for keep in [
        "[1] shroudlink: client 2eaa65d2d4c437f9 is addon 0.8.0, UI protocol 3",
        "[1] shroudlink: client 2eaa65d2d4c437f9 is an addon older than 0.6 (no hello)",
        "[1] world: client 2eaa65d2d4c437f9 is player 1 (the only unmatched one)",
        "[I 1] [kiln] net: last-server.json: welcome from srv-76bd0efb99c3",
        "[I 1] [kiln] net: lab peer 0x80 kicked (reason 2)",
        "[I 1] [service:kiln-players.dll] players: server world session ended (quit): 2 player(s) left with it",
    ] {
        assert_eq!(redact(keep, &r), keep);
    }
    // the names a log shows also go where a line does not say it is a player
    let log = "players: joined slot 1 entity 7 'Brimwyn' (steam 0, admin 0, perms 0x1)\nnet: Al (0x9) joined with Kiln x\n";
    assert_eq!(player_names(log), vec!["Brimwyn".to_string(), "Al".to_string()]);
    let mut r2 = r.clone();
    r2.add_players_from(log);
    assert_eq!(redact("chat-plus: welcome back, Brimwyn! Also Al.", &r2), "chat-plus: welcome back, <player>! Also <player>.",
        "short names explicitly identified by a log must not leak in other lines");
    assert_eq!(redact("Brimwynne", &r2), "Brimwynne", "whole words only");
    // the local player keeps the Steam name token
    let mut me = r.clone();
    me.add_whole_word("Frosty", "<steam-name>");
    assert_eq!(redact("players: joined slot 0 entity 1 'Frosty' (steam 0, admin 1, perms 0x3f)", &me),
        "players: joined slot 0 entity 1 '<steam-name>' (steam 0, admin 1, perms 0x3f)");
}

#[test]
fn redacts_ipv6_macs_mails_and_plain_text_secrets() {
    let r = Redactor::new(Some(HOME), Some("frostling"), Some("frost-desk"));
    assert_eq!(redact("join [2001:db8:85a3::8a2e:370:7334]:15636 or fe80::1c2d:3e4f%eth0", &r), "join [<ip>]:15636 or <ip>%eth0");
    assert_eq!(redact("2001:0db8:0000:0000:0000:ff00:0042:8329 then", &r), "<ip> then");
    assert_eq!(redact("pad 00:1a:2b:3c:4d:5e connected", &r), "pad <mac> connected");
    assert_eq!(redact("mail frost.ling+kiln@example.co.uk.", &r), "mail <email>.");
    for keep in [
        "[I 22:30:56.603] at 12:30:45", "loopback ::1 and ::", "keen::ItemCategory abc::def", "kdh1:8f21dcb1097232d5",
        "kiln.world@4 period@resolved", "Kiln.Host 0.2.0.0 (mod API 0.2.10)", "@types/node", "deadbeef:cafe",
    ] {
        assert_eq!(redact(keep, &r), keep);
    }
    assert_eq!(redact("join 0.2.0.0 and 10.0.0.2", &r), "join 0.2.0.0 and <ip>", "0.x.x.x is a version, never a host");
    // plain text and INI: the value after a secret's name
    assert_eq!(redact("[Server]\nPassword=hunter2\nApiKey = abc123\nShortcutKey=0x2D\n", &r),
        "[Server]\nPassword=<redacted>\nApiKey = <redacted>\nShortcutKey=0x2D\n");
    assert_eq!(redact("GET /x?token=abc&page=2 token: abc, server_password: 'p w'", &r),
        "GET /x?token=<redacted>&page=2 token: <redacted>, server_password: '<redacted>'");
    assert_eq!(redact("%command% -password hunter2 --apikey x -log", &r), "%command% -password <redacted> --apikey <redacted> -log");
    for keep in [
        "the admin token and endpoint", "\"token\": \"<redacted>\",", "\"tokens\": [", "password=", "credential::Store",
        "client-checks pass: pre", "fields named like passwords, tokens, keys",
    ] {
        assert_eq!(redact(keep, &r), keep);
    }
    // a report redacted twice does not change
    let once = redact("token=abc fe80::1 a@b.org players: joined slot 1 entity 7 'Mia' (steam 0)", &r);
    assert_eq!(redact(&once, &r), once);
}

#[test]
fn json_fields_that_name_people_are_redacted() {
    for k in ["userName", "user_name", "accountName", "personaName", "playerName", "character_name", "email", "contactEmail", "api-key"] {
        assert!(is_secret_key(k), "{k}");
    }
    for k in ["name", "displayName", "modName", "keybind", "players", "emailVerifiedAt"] {
        assert!(!is_secret_key(k), "{k}");
    }
}

// ---------------------------------------------------------------- the local Steam account, on every Steam layout

const LOGINUSERS: &str = "\"users\"\n{\n\t\"76561198000000009\"\n\t{\n\t\t\"AccountName\"\t\t\"oryx_acct\"\n\t\t\"PersonaName\"\t\t\"Oryx593\"\n\t\t\"MostRecent\"\t\t\"1\"\n\t}\n}\n";

/// A fake home with one Steam root at `rel` (with `steamapps/`, as `steam::roots_at` wants), its loginusers.vdf.
fn steam_home(name: &str, user: &str, rel: &str, loginusers: Option<&str>) -> (PathBuf, PathBuf) {
    let base = std::env::temp_dir().join(format!("km-report-steam-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&base);
    let home = base.join(user);
    let root = home.join(rel);
    std::fs::create_dir_all(root.join("steamapps")).unwrap();
    std::fs::create_dir_all(root.join("config")).unwrap();
    if let Some(t) = loginusers {
        std::fs::write(root.join("config/loginusers.vdf"), t).unwrap();
    }
    (base, home)
}

fn steam_redactor(home: &Path) -> Redactor {
    let roots = crate::steam::roots_at(home);
    assert_eq!(roots.len(), 1, "the fixture's Steam root is found: {roots:?}");
    let mut r = Redactor::new(Some(&home.to_string_lossy()), None, None);
    r.add_steam_accounts(&roots, home);
    r
}

/// Every place a Linux report shows the local Steam names (oryx_acct, Oryx593): none may survive.
fn assert_no_steam_names(r: &Redactor, layout: &str) {
    for text in [
        "[I 22:31:42.935] [service:kiln-players.dll] players: joined slot 0 entity 1 'Oryx593' (steam 76561198000000009, admin 1, perms 0x3f) [event 1]",
        "[I 22:31:36.187] [kiln] net: Oryx593 (0x80) joined with Kiln 0.2.0-dev.29.21: 6 mod(s)",
        "[1794424596] shroudlink: client 2eaa65d2d4c437f9 is Oryx593",
        "[1] world: client 2eaa65d2d4c437f9 is player 1 (the only unmatched one) (ORYX593)",
        "[I 1] [mod:chat-plus] welcome back, oryx593! saved Oryx593_world.json and oryx593-backup",
        "Folder: /run/media/oryx_acct/Games/SteamLibrary/steamapps/common/Enshrouded",
        r"save dir Z:\run\media\Oryx_Acct\Saves",
    ] {
        let out = redact(text, r);
        assert!(!out.to_ascii_lowercase().contains("oryx"), "{layout}: {text}\n  -> {out}");
    }
}

#[test]
fn the_local_steam_names_are_replaced_on_every_steam_layout() {
    for (name, user, rel) in [
        ("native", "oryx", ".local/share/Steam"),
        ("debian", "oryx", ".steam/debian-installation"),
        ("flatpak", "oryx", ".var/app/com.valvesoftware.Steam/.local/share/Steam"),
        ("flatpak-data", "oryx", ".var/app/com.valvesoftware.Steam/data/Steam"),
        ("snap", "oryx", "snap/steam/common/.local/share/Steam"),
        // a Steam Deck: the user is `deck`, a word Kiln's files are full of, so only Steam's names say who it is
        ("deck", "deck", ".local/share/Steam"),
    ] {
        let (base, home) = steam_home(name, user, rel, Some(LOGINUSERS));
        assert_no_steam_names(&steam_redactor(&home), name);
        let _ = std::fs::remove_dir_all(base);
    }
}

#[test]
fn the_signed_in_persona_comes_from_localconfig_when_loginusers_does_not_have_it() {
    // loginusers.vdf without the account (a fresh Steam, a login that is not remembered): userdata/<id>/config/localconfig.vdf
    // still names the signed-in account's persona, and Steam's registry.vdf its login name
    let (base, home) = steam_home("localconfig", "deck", ".local/share/Steam", None);
    let root = home.join(".local/share/Steam");
    std::fs::create_dir_all(root.join("userdata/39734281/config")).unwrap();
    std::fs::write(root.join("userdata/39734281/config/localconfig.vdf"),
        "\"UserLocalConfigStore\"\n{\n\t\"friends\"\n\t{\n\t\t\"PersonaName\"\t\t\"Oryx593\"\n\t}\n}\n").unwrap();
    std::fs::write(home.join(".steam/registry.vdf").tap_dir(),
        "\"Registry\"\n{\n\t\"HKCU\"\n\t{\n\t\t\"Software\"\n\t\t{\n\t\t\t\"Valve\"\n\t\t\t{\n\t\t\t\t\"Steam\"\n\t\t\t\t{\n\t\t\t\t\t\"AutoLoginUser\"\t\t\"oryx_acct\"\n\t\t\t\t}\n\t\t\t}\n\t\t}\n\t}\n}\n").unwrap();
    assert_no_steam_names(&steam_redactor(&home), "localconfig");
    let _ = std::fs::remove_dir_all(base);
}

trait TapDir {
    fn tap_dir(self) -> Self;
}
impl TapDir for PathBuf {
    /// Creates the parent folder, for a write.
    fn tap_dir(self) -> Self {
        std::fs::create_dir_all(self.parent().unwrap()).unwrap();
        self
    }
}

#[test]
fn os_release_names() {
    assert_eq!(os_release("NAME=\"Arch Linux\"\nPRETTY_NAME=\"Arch Linux\"\nID=arch\n"), (Some("Arch Linux".into()), Some("arch".into())));
    assert_eq!(os_release("NAME=SteamOS\nID=steamos\n"), (Some("SteamOS".into()), Some("steamos".into())));
    assert_eq!(os_release(""), (None, None));
}

// ---------------------------------------------------------------- fixtures

struct Fx {
    root: PathBuf,
    game: PathBuf,
}

impl Fx {
    fn new(name: &str) -> Fx {
        let root = std::env::temp_dir().join(format!("km-report-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let game = root.join("Enshrouded");
        std::fs::create_dir_all(&game).unwrap();
        Fx { root, game }
    }

    fn w(&self, rel: &str, bytes: impl AsRef<[u8]>) {
        let p = self.game.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, bytes).unwrap();
    }

    fn rm(&self, rel: &str) {
        std::fs::remove_file(self.game.join(rel)).unwrap();
    }

    fn install(&self, platform: Platform) -> GameInstall {
        GameInstall {
            id: "c7a3e1f0-2b4d-4e6f-8a9b-0c1d2e3f4a5b".into(),
            kind: GameKind::Client,
            path: self.game.clone(),
            exe: "enshrouded.exe".into(),
            app_id: crate::CLIENT_APP_ID,
            library: None,
            platform,
            prefix: None,
            build_id: Some("26430253".into()),
            exe_sha256: None,
            steam_flavor: None,
            path_mode: PathMode::Native,
            // a Steam install (the usual player): a custom folder starts directly and has no Steam launch options
            source: "steam".into(),
        }
    }

    fn input(&self) -> ReportInput {
        ReportInput {
            install: Some(self.install(Platform::Windows)),
            dirs: Some(DataDirs::at(self.root.join("data"))),
            tool: "kiln-launcher test".into(),
            roots: Some(Vec::new()),
            deck: Some(false),
            redactor: Some(red(&self.root)),
            // the test machine's own Windows compatibility settings stay out (a flagged kiln-launcher.exe anywhere on
            // it would add compat-run-as-admin to every report); the section still shows on Windows, as "none"
            compat_layers: if cfg!(windows) { Some(Ok(Vec::new())) } else { None },
            ..Default::default()
        }
    }

    /// The receipt over these files as they are now.
    fn receipt(&self, files: &[&str]) {
        let files: Vec<serde_json::Value> = files.iter().map(|f| {
            let (sha, size) = crate::hash::sha256_file(&self.game.join(f)).unwrap();
            serde_json::json!({"path": f, "sha256": sha, "size": size, "component": "core"})
        }).collect();
        self.w("kiln/.install.json", serde_json::to_vec(&serde_json::json!({
            "format": 1, "installId": "c7a3e1f0-2b4d-4e6f-8a9b-0c1d2e3f4a5b", "installed": "2026-11-10T10:00:00Z",
            "installer": "kiln-launcher test", "runtime": {"version": "0.2.0-dev.22", "components": ["core"]}, "side": "client",
            "files": files, "replaced": [],
        })).unwrap());
    }

    fn profile(&self, dropins: serde_json::Value, mods: serde_json::Value) {
        self.w("kiln/profile.json", serde_json::to_vec(&serde_json::json!({
            "format": 1, "id": "my-mods", "name": "My mods", "generation": 3, "dropins": dropins,
            "configDir": format!(r"Z:\var\home\frostling\.local\share\kiln\profiles\my-mods\config"),
            "mods": mods,
        })).unwrap());
    }

    fn boot(&self, safe_idle: Option<&str>) {
        self.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
            "format": 1, "kiln": "0.2.0-dev.22", "pid": 412, "written": "2026-11-10T11:00:00Z", "side": "client",
            "exe": {"name": "enshrouded.exe", "verified": safe_idle.is_none()}, "policy": "verified-only", "hooks": safe_idle.is_none(),
            "safeIdle": safe_idle, "profile": {"mode": "active", "id": "my-mods", "generation": 3,
                "configDir": r"Z:\var\home\frostling\.local\share\kiln\profiles\my-mods\config"},
            "paths": {"game": r"Z:\var\home\frostling\Enshrouded"}, "chain": [], "plugins": [], "errors": [],
        })).unwrap());
    }

    /// Kiln installed and healthy: nothing to find.
    fn healthy(name: &str) -> Fx {
        let f = Fx::new(name);
        f.w("enshrouded.exe", b"MZ not really the game");
        f.w("dinput8.dll", crate::pe::build_test_dll(&["KilnProxyInfo"], b""));
        f.w("kiln/kiln-core.dll", b"core bytes");
        f.w("kiln/Kiln.Host.dll", b"host bytes");
        f.receipt(&["dinput8.dll", "kiln/kiln-core.dll", "kiln/Kiln.Host.dll"]);
        let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
        f.w(&format!("kiln/sigdb/builds/client/{sha}.json"), format!(r#"{{"sha256":"{sha}","side":"client","verified":true}}"#));
        f.profile(serde_json::json!(false), serde_json::json!({"kiln": [{"id": "chat-plus", "version": "1.0.0", "path": r"Z:\var\home\frostling\.local\share\kiln\library\kiln\chat-plus\1.0.0+aaaaaaaa"}]}));
        f.boot(None);
        f.w("kiln/state/mods.json", br#"{"format":1,"pid":412,"written":"2026-11-10T11:00:01Z","generation":3,"mods":[{"id":"chat-plus","version":"1.0.0","state":"loaded"}]}"#);
        f.w("kiln/logs/kiln.log", "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\r\n[I 11:00:00.100] [kiln] boot complete; handing control to the game\r\n");
        f.w("kiln/logs/proxy.log", "proxy: Kiln dinput8 0.2.0-dev.22\n");
        f.w("enshrouded.log", "game log\n");
        f
    }
}

impl Drop for Fx {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.root);
    }
}

fn ids(r: &Report) -> Vec<&str> {
    r.findings.iter().filter(|f| f.level != Level::Info).map(|f| f.id.as_str()).collect()
}

fn finding<'a>(r: &'a Report, id: &str) -> &'a Finding {
    r.findings.iter().find(|f| f.id == id).unwrap_or_else(|| panic!("no {id} in {:#?}", r.findings))
}

fn sf_no_profile() -> serde_json::Value {
    serde_json::json!({
        "pid": 412, "mode": "off",
        "gameProfile": {"exact": false, "target": "enshrouded.exe", "profilesRead": 36},
        "mods": [{"id":"epic-boots","state":"skipped","reason":"no ShroudForge profile for this game build"},
                 {"id":"other-pack","state":"skipped"}, {"id":"disabled-pack","state":"off"}]
    })
}

#[test]
fn sf_profile_missing_names_only_skipped_mods_and_reaches_the_summary_and_json() {
    let f = Fx::healthy("sf-profile-missing");
    f.w("kiln/state/shroudforge.json", sf_no_profile().to_string());
    let r = build(&f.input());
    let n = finding(&r, "sf-profile-missing");
    assert_eq!(n.level, Level::Problem);
    assert!(n.text.contains("epic-boots") && n.text.contains("other-pack") && !n.text.contains("disabled-pack"));
    assert!(n.text.contains("0.2.0-dev.22") && n.text.contains("ShroudForge") && n.text.contains("profile"));
    assert!(r.summary.contains(&format!("[problem] {}", n.text)));
    let doc: serde_json::Value = serde_json::from_str(file(&r, "report.json").unwrap()).unwrap();
    let rows: Vec<_> = doc["findings"].as_array().unwrap().iter().filter(|f| f["id"] == n.id).collect();
    assert_eq!(rows.len(), 1);
    assert_eq!(rows[0]["level"], "problem");
    assert_eq!(rows[0]["text"], n.text);
}

#[test]
fn sf_profile_missing_distinguishes_the_last_boot_from_the_later_install_kr_exkr() {
    let f = Fx::healthy("sf-profile-update");
    let mut receipt: serde_json::Value = serde_json::from_slice(&std::fs::read(f.game.join("kiln/.install.json")).unwrap()).unwrap();
    receipt["runtime"]["version"] = "0.2.0-dev.32.38+20261212.447d32e".into();
    receipt["updated"] = "2026-12-13T13:20:12Z".into();
    f.w("kiln/.install.json", receipt.to_string());
    f.w("kiln/logs/kiln.log", "[I 10:40:39.361] [kiln] Kiln 0.2.0-dev.32.22+20261205.4c26970 starting (pid 43136)\n");
    let mut boot: serde_json::Value = serde_json::from_slice(&std::fs::read(f.game.join("kiln/state/boot.json")).unwrap()).unwrap();
    boot["pid"] = 43136.into();
    boot["kiln"] = "0.2.0-dev.32.22".into();
    boot["started"] = "2026-12-12T15:40:39Z".into();
    boot["written"] = "2026-12-12T15:40:41Z".into();
    f.w("kiln/state/boot.json", boot.to_string());
    let mut state = sf_no_profile();
    state["pid"] = 43136.into();
    state["updated"] = 1797090041.into();
    f.w("kiln/state/shroudforge.json", state.to_string());
    let r = build(&f.input());
    let n = finding(&r, "sf-profile-missing");
    assert_eq!(n.level, Level::Warning);
    assert!(n.text.contains("epic-boots") && n.text.contains("0.2.0-dev.32.22") && n.text.contains("0.2.0-dev.32.38"), "{n:?}");
    assert!(n.text.contains("Restart") && !n.text.contains("Check for a Kiln update"), "{n:?}");
    assert!(r.summary.contains(&format!("[warning] {}", n.text)));
    assert_eq!(r.facts.versions()["kiln"], "0.2.0-dev.32.38+20261212.447d32e");
}

#[test]
fn sf_profile_missing_handles_reinstall_and_boot_without_build_metadata() {
    let f = Fx::healthy("sf-profile-reinstall");
    f.rm("kiln/logs/kiln.log");
    let mut receipt: serde_json::Value = serde_json::from_slice(&std::fs::read(f.game.join("kiln/.install.json")).unwrap()).unwrap();
    receipt["runtime"]["version"] = "0.2.0-dev.22+first".into();
    f.w("kiln/.install.json", receipt.to_string());
    let mut state = sf_no_profile();
    state["written"] = "2026-11-10T11:00:00Z".into();
    state["mods"] = (1..=7).map(|i| serde_json::json!({"state":"skipped","id":format!("mod-{i}")})).collect();
    f.w("kiln/state/shroudforge.json", state.to_string());
    let report = build(&f.input());
    let n = finding(&report, "sf-profile-missing");
    assert_eq!(n.level, Level::Problem);
    assert!(n.text.contains("mod-5 and 2 more") && !n.text.contains("mod-6"), "{n:?}");
    receipt["updated"] = "2026-11-10T11:30:00Z".into();
    f.w("kiln/.install.json", receipt.to_string());
    let after = build(&f.input());
    let n = finding(&after, "sf-profile-missing");
    assert_eq!(n.level, Level::Warning);
    assert!(n.text.contains("Restart the game or server and try again. If the mods still fail"), "{n:?}");
}

#[test]
fn sf_profile_missing_requires_a_matching_start_and_skipped_mods() {
    let f = Fx::healthy("sf-profile-negative");
    for change in [
        serde_json::json!({"pid": 413}), serde_json::json!({"pid": null}),
        serde_json::json!({"mode":"hosted"}), serde_json::json!({"mode":"self-hosted"}),
        serde_json::json!({"gameProfile":{"exact":true}}), serde_json::json!({"gameProfile":null}),
        serde_json::json!({"gameProfile":{"exact":"false"}}), serde_json::json!({"mods":[]}),
        serde_json::json!({"mods":[{"id":"inactive","state":"off"}]}),
    ] {
        let mut state = sf_no_profile();
        state.as_object_mut().unwrap().extend(change.as_object().unwrap().clone());
        f.w("kiln/state/shroudforge.json", state.to_string());
        assert!(!ids(&build(&f.input())).contains(&"sf-profile-missing"), "{change}");
    }
    // A newer start can have a log but no boot.json yet.
    f.w("kiln/state/shroudforge.json", sf_no_profile().to_string());
    f.w("kiln/logs/kiln.log", "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.23 starting (pid 414)\n");
    assert!(!ids(&build(&f.input())).contains(&"sf-profile-missing"));
    // Wine can reuse the same pid. The state predates the new boot.
    f.rm("kiln/logs/kiln.log");
    let mut boot: serde_json::Value = serde_json::from_slice(&std::fs::read(f.game.join("kiln/state/boot.json")).unwrap()).unwrap();
    boot["started"] = "2026-11-10T10:59:58Z".into();
    f.w("kiln/state/boot.json", boot.to_string());
    let mut state = sf_no_profile();
    state["updated"] = 1.into();
    f.w("kiln/state/shroudforge.json", state.to_string());
    assert!(!ids(&build(&f.input())).contains(&"sf-profile-missing"));
    f.w("kiln/state/shroudforge.json", sf_no_profile().to_string());
    assert_eq!(finding(&build(&f.input()), "sf-profile-missing").level, Level::Problem);
}

fn file<'a>(r: &'a Report, name: &str) -> Option<&'a str> {
    r.files.iter().find(|(n, _)| n == name).map(|(_, b)| std::str::from_utf8(b).unwrap())
}

// ---------------------------------------------------------------- findings

fn sf_report_mod(f: &Fx, folder: &str, id: &str, version: &str) {
    f.w(&format!("{folder}/mod.json"), serde_json::to_vec(&serde_json::json!({
        "id": id, "name": "Unlimited Flight", "version": version, "capabilities": ["runtime"],
    })).unwrap());
    f.w(&format!("{folder}/extended.mod.json"), br#"{"schemaVersion":1,"enabled":true,"launcher":"SF"}"#);
}

const SF_OWN: &str = "mods/my-flight-copy";
const SF_BUNDLED: &str = "kiln/plugins/shroudforge/mods/bundled-flight";

#[test]
fn sf_mod_bundled_newer_notes_older_copy_by_manifest_id_without_changing_it() {
    let f = Fx::healthy("sf-bundled-older");
    sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", "1.2.0");
    sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", "1.3.0");
    let paths: Vec<_> = [SF_OWN, SF_BUNDLED].into_iter().flat_map(|d| ["mod.json", "extended.mod.json"]
        .map(|n| f.game.join(d).join(n))).collect();
    let before: Vec<_> = paths.iter().map(|p| std::fs::read(p).unwrap()).collect();

    let r = build(&f.input());
    let found: Vec<_> = r.findings.iter().filter(|x| x.id == "sf-mod-bundled-newer").collect();
    assert_eq!(found.len(), 1, "{:?}", r.findings);
    assert_eq!(found[0].level, Level::Info);
    assert_eq!(found[0].text, "sf-unlimited-flight 1.2.0 is older than the 1.3.0 Kiln brings.");
    assert!(r.summary.contains(&format!("[note] {}", found[0].text)));
    let json: serde_json::Value = serde_json::from_str(file(&r, "report.json").unwrap()).unwrap();
    let note = json["findings"].as_array().unwrap().iter().find(|x| x["id"] == "sf-mod-bundled-newer").unwrap();
    assert_eq!(note["level"], "info", "notes use the existing serialized level");
    assert!(r.errors.is_empty(), "{:?}", r.errors);
    assert_eq!(paths.iter().map(|p| std::fs::read(p).unwrap()).collect::<Vec<_>>(), before);
    assert!(!r.files.iter().any(|(n, _)| n.ends_with("/mod.json") || n.ends_with("/extended.mod.json")));
}

#[test]
fn sf_mod_bundled_newer_equal_versions_do_not_fire() {
    let f = Fx::healthy("sf-bundled-equal");
    for (own, bundled) in [("1.3.0", "1.3.0"), ("1.3.0+player", "1.3.0+kiln")] {
        sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", own);
        sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", bundled);
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "sf-mod-bundled-newer"), "{:?}", r.findings);
        assert!(r.errors.is_empty(), "{:?}", r.errors);
    }
}

#[test]
fn sf_mod_bundled_newer_newer_copy_does_not_fire() {
    let f = Fx::healthy("sf-bundled-newer");
    sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", "1.4.0");
    sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", "1.3.0");
    let r = build(&f.input());
    assert!(!r.findings.iter().any(|x| x.id == "sf-mod-bundled-newer"), "{:?}", r.findings);
    assert!(r.errors.is_empty(), "{:?}", r.errors);
}

#[test]
fn sf_mod_bundled_newer_uses_semver_numeric_and_prerelease_precedence() {
    let f = Fx::healthy("sf-bundled-semver");
    for (own, bundled, fires) in [("1.9.0", "1.10.0", true), ("1.10.0", "1.9.0", false),
        ("1.3.0-rc.2", "1.3.0-rc.10", true), ("1.3.0-rc.1", "1.3.0", true), ("1.3.0", "1.3.0-rc.1", false)] {
        sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", own);
        sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", bundled);
        let r = build(&f.input());
        assert_eq!(r.findings.iter().any(|x| x.id == "sf-mod-bundled-newer"), fires, "{own} vs {bundled}: {:?}", r.findings);
        assert!(r.errors.is_empty(), "{:?}", r.errors);
    }
}

#[test]
fn sf_mod_bundled_newer_no_matching_bundled_copy_does_not_fire() {
    let f = Fx::healthy("sf-bundled-absent");
    sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", "1.2.0");
    let r = build(&f.input());
    assert!(!r.findings.iter().any(|x| x.id == "sf-mod-bundled-newer"));
    assert!(r.errors.is_empty(), "{:?}", r.errors);
    // Even a matching folder name is not a matching manifest id (ids are case-sensitive in this format).
    sf_report_mod(&f, "kiln/plugins/shroudforge/mods/my-flight-copy", "SF-Unlimited-Flight", "1.3.0");
    let r = build(&f.input());
    assert!(!r.findings.iter().any(|x| x.id == "sf-mod-bundled-newer"));
    assert!(r.errors.is_empty(), "{:?}", r.errors);
}

#[test]
fn sf_mod_bundled_newer_bad_manifests_on_either_side_are_not_readable_not_findings() {
    for folder in [SF_OWN, SF_BUNDLED] {
        for fault in ["missing", "directory", "json", "id", "version", "semver", "extended"] {
            let f = Fx::healthy("sf-bundled-bad-manifest");
            sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", "1.2.0");
            sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", "1.3.0");
            let manifest = format!("{folder}/mod.json");
            match fault {
                "missing" => f.rm(&manifest),
                "directory" => {
                    f.rm(&manifest);
                    std::fs::create_dir(f.game.join(&manifest)).unwrap();
                }
                "json" => f.w(&manifest, b"not JSON"),
                "id" => f.w(&manifest, br#"{"version":"1.2.0"}"#),
                "version" => f.w(&manifest, br#"{"id":"sf-unlimited-flight"}"#),
                "semver" => f.w(&manifest, br#"{"id":"sf-unlimited-flight","version":"broken"}"#),
                "extended" => f.w(&format!("{folder}/extended.mod.json"), b"not JSON"),
                _ => unreachable!(),
            }
            let r = build(&f.input());
            assert!(!r.findings.iter().any(|x| x.id == "sf-mod-bundled-newer"), "{folder}: {fault}: {:?}", r.findings);
            assert!(r.errors.iter().any(|e| e.contains(folder)), "{folder}: {fault}: {:?}", r.errors);
            assert!(r.summary.contains("== Not readable =="), "{}", r.summary);
            assert!(!r.summary.contains(&f.root.to_string_lossy().to_string()), "paths must be redacted");
        }
    }
}

#[cfg(unix)]
#[test]
fn sf_mod_bundled_newer_linked_inputs_are_not_followed() {
    for folder in [SF_OWN, SF_BUNDLED] {
        for input in ["root", "folder", "mod.json", "extended.mod.json"] {
            let f = Fx::healthy("sf-bundled-link");
            sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", "1.2.0");
            sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", "1.3.0");
            let path = match input {
                "root" => f.game.join(folder).parent().unwrap().to_path_buf(),
                "folder" => f.game.join(folder),
                name => f.game.join(folder).join(name),
            };
            let outside = f.root.join("linked-input");
            std::fs::rename(&path, &outside).unwrap();
            std::os::unix::fs::symlink(&outside, &path).unwrap();
            let r = build(&f.input());
            assert!(!r.findings.iter().any(|x| x.id == "sf-mod-bundled-newer"), "{folder}: {input}: {:?}", r.findings);
            assert!(r.errors.iter().any(|e| e.contains("link")), "{folder}: {input}: {:?}", r.errors);
        }
    }
}

#[test]
fn sf_mod_bundled_newer_nonstandard_versions_are_not_guessed() {
    let f = Fx::healthy("sf-bundled-version-edges");
    for version in ["v1.2.0", "V1.2.0", "1.2", "1", "release-one", "1.2.0-01", "1.2.0-rc.1+build", "2147483648.0.0"] {
        for (own, bundled) in [(version, "2147483647.0.0"), ("0.0.0", version)] {
            sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", own);
            sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", bundled);
            let r = build(&f.input());
            assert!(!r.findings.iter().any(|x| x.id == "sf-mod-bundled-newer"), "{own} vs {bundled}: {:?}", r.findings);
            assert!(!r.errors.is_empty(), "{own} vs {bundled}");
        }
    }
}

#[test]
fn sf_mod_bundled_newer_bad_manifest_does_not_hide_other_findings() {
    let f = Fx::healthy("sf-bundled-other-findings");
    sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", "1.2.0");
    sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", "1.3.0");
    sf_report_mod(&f, "mods/aaa-broken", "broken", "1.0.0");
    f.w("mods/aaa-broken/mod.json", b"not JSON");
    f.rm("kiln/kiln-core.dll");
    let r = build(&f.input());
    assert_eq!(finding(&r, "sf-mod-bundled-newer").text, "sf-unlimited-flight 1.2.0 is older than the 1.3.0 Kiln brings.");
    finding(&r, "files-missing");
    assert!(r.errors.iter().any(|e| e.contains("aaa-broken")), "{:?}", r.errors);
}

#[cfg(unix)]
#[test]
fn sf_mod_bundled_newer_detection_does_not_follow_links_or_read_native_payloads() {
    for input in ["native-plugin.ini", "payload.dll", "src"] {
        let f = Fx::healthy("sf-bundled-detection-link");
        sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", "1.2.0");
        sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", "1.3.0");
        f.rm(&format!("{SF_OWN}/extended.mod.json"));
        let outside = f.root.join("outside-game");
        std::fs::create_dir(&outside).unwrap();
        match input {
            "native-plugin.ini" => {
                std::fs::write(outside.join(input), b"[Plugin]\nDll=bin/sf.dll\n").unwrap();
            }
            "payload.dll" => {
                f.w(&format!("{SF_OWN}/native-plugin.ini"), b"[Plugin]\nDll=payload.dll\n");
                std::fs::write(outside.join(input), crate::pe::build_test_dll(&["SfPlugin"], b"")).unwrap();
            }
            "src" => {
                std::fs::create_dir(outside.join(input)).unwrap();
                std::fs::write(outside.join(input).join("mod.lua"), b"return {}").unwrap();
            }
            _ => unreachable!(),
        }
        std::os::unix::fs::symlink(outside.join(input), f.game.join(SF_OWN).join(input)).unwrap();
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "sf-mod-bundled-newer"), "{input}: {:?}", r.findings);
    }
}

#[test]
fn sf_mod_bundled_newer_ignores_unrelated_mod_folders() {
    let f = Fx::healthy("sf-bundled-other-engines");
    f.w("mods/native-only/native-plugin.ini", b"[Plugin]\nDll=mod.dll\n");
    f.w("mods/emf/mod.json", br#"{"id":"emf-mod","name":"EMF mod","version":"v1","dll":"mod.dll"}"#);
    let r = build(&f.input());
    assert!(r.errors.is_empty(), "{:?}", r.errors);
}

#[test]
fn sf_mod_bundled_newer_recognizes_legacy_lua_and_schema_metadata() {
    for marker in ["schema", "mod.lua", "src/mod.lua"] {
        let f = Fx::healthy("sf-bundled-legacy-metadata");
        sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", "1.2.0");
        sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", "1.3.0");
        f.rm(&format!("{SF_OWN}/extended.mod.json"));
        if marker == "schema" {
            f.w(&format!("{SF_OWN}/mod.json"), br#"{"id":"sf-unlimited-flight","name":"Flight","version":"1.2.0","$schema":"https://example.invalid/shroudforge/mod.json"}"#);
        } else {
            f.w(&format!("{SF_OWN}/{marker}"), b"return {}");
        }
        let r = build(&f.input());
        finding(&r, "sf-mod-bundled-newer");
        assert!(r.errors.is_empty(), "{marker}: {:?}", r.errors);
    }
}

#[cfg(not(windows))]
#[test]
fn sf_mod_bundled_newer_uses_windows_folder_case_under_proton() {
    let f = Fx::healthy("sf-bundled-proton-case");
    sf_report_mod(&f, "MoDs/My-Flight-Copy", "sf-unlimited-flight", "1.2.0");
    sf_report_mod(&f, "kiln/PlUgInS/ShRoUdFoRgE/MoDs/Bundled-Flight", "sf-unlimited-flight", "1.3.0");
    let mut input = f.input();
    input.install.as_mut().unwrap().platform = Platform::Proton;
    let r = build(&input);
    assert_eq!(finding(&r, "sf-mod-bundled-newer").text, "sf-unlimited-flight 1.2.0 is older than the 1.3.0 Kiln brings.");
    assert!(r.errors.is_empty(), "{:?}", r.errors);
}

#[cfg(windows)]
#[test]
fn sf_mod_bundled_newer_handles_windows_verbatim_paths_and_folder_case() {
    let f = Fx::healthy("sf-bundled-windows-path");
    sf_report_mod(&f, "MoDs/My-Flight-Copy", "sf-unlimited-flight", "1.2.0");
    sf_report_mod(&f, "KiLn/PlUgInS/ShRoUdFoRgE/MoDs/Bundled-Flight", "sf-unlimited-flight", "1.3.0");
    let mut input = f.input();
    let game = f.game.canonicalize().unwrap();
    assert!(game.to_string_lossy().starts_with(r"\\?\"), "{}", game.display());
    input.install.as_mut().unwrap().path = game;
    let r = build(&input);
    assert_eq!(finding(&r, "sf-mod-bundled-newer").text, "sf-unlimited-flight 1.2.0 is older than the 1.3.0 Kiln brings.");
    assert!(r.errors.is_empty(), "{:?}", r.errors);
}

#[test]
fn sf_mod_bundled_newer_privacy_notice_discloses_manifest_metadata() {
    let f = Fx::healthy("sf-bundled-privacy-notice");
    sf_report_mod(&f, SF_OWN, "sf-unlimited-flight", "1.2.0");
    sf_report_mod(&f, SF_BUNDLED, "sf-unlimited-flight", "1.3.0");
    let r = build(&f.input());
    assert!(r.summary.contains("manifest ids and versions"), "{}", r.summary);
    let preview = contents(&r);
    let notice = preview.never.iter().find(|x| x.id == "mods").unwrap();
    assert!(notice.text.contains("manifest ids and versions"), "{}", notice.text);
}

#[test]
fn healthy_install_finds_nothing() {
    let f = Fx::healthy("healthy");
    let r = build(&f.input());
    assert_eq!(ids(&r), Vec::<&str>::new(), "{}", r.summary);
    assert!(r.errors.is_empty(), "{:?}", r.errors);
    assert!(r.summary.contains("Known to Kiln: yes"), "{}", r.summary);
    assert!(r.summary.contains("chat-plus"));
    for name in ["summary.txt", "report.json", "game/kiln/logs/kiln.log", "game/kiln/state/boot.json", "game/kiln/profile.json",
        "game/kiln/.install.json", "listings/game-folder.txt", "listings/kiln-folder.txt"] {
        assert!(file(&r, name).is_some(), "{name} missing");
    }
}

/// (0.2.0-dev.29.18) The facts a public post may name: Kiln's version, the system, the game's build and how many mods
/// are on (never which), also in report.json.
#[test]
fn the_public_facts_name_versions_and_a_mod_count_not_the_mods() {
    let f = Fx::healthy("public-facts");
    let r = build(&f.input());
    assert_eq!(r.facts.kiln.as_deref(), Some("0.2.0-dev.22"));
    assert_eq!(r.facts.mods_on, Some(1));
    assert!(!r.facts.os.is_empty());
    let json: serde_json::Value = serde_json::from_str(file(&r, "report.json").unwrap()).unwrap();
    // the relay's shape (docs/relay-api.md): {kiln, launcher, os, runner, gameBuild, modsOn, deck}
    let v = &json["versions"];
    assert_eq!((v["kiln"].as_str(), v["modsOn"].as_u64(), v["deck"].as_bool()), (Some("0.2.0-dev.22"), Some(1), Some(false)));
    assert_eq!(v["runner"], "Windows");
    assert!(v.get("launcher").is_none(), "the tool here is not a launcher's");
    assert!(!v.to_string().contains("chat-plus"), "{v}");
    // with the launcher as the tool, its version
    let mut input = f.input();
    input.tool = "kiln-launcher 0.2.0-dev.29.18 beta 3".into();
    let r = build(&input);
    assert_eq!(r.facts.versions()["launcher"], "0.2.0-dev.29.18");
    // report.json alone for a post without the zip: the launcher's version, the findings, the versions, nothing else
    // (not when it was written, not the test build's number: the post shows neither)
    let alone: serde_json::Value = serde_json::from_slice(&public_json(&r)).unwrap();
    let mut keys: Vec<&str> = alone.as_object().unwrap().keys().map(String::as_str).collect();
    keys.sort();
    assert_eq!(keys, ["findings", "format", "tool", "versions"]);
    assert_eq!((alone["format"].as_u64(), alone["tool"].as_str()), (Some(1), Some("kiln-launcher 0.2.0-dev.29.18")));
}

/// (0.2.0-dev.29.18) The zip in memory is the zip on disk: the same files with the same bytes (the launcher sends it
/// without writing it to a shared temp folder).
#[cfg(feature = "zip")]
#[test]
fn the_zip_in_memory_holds_what_the_zip_on_disk_holds() {
    let f = Fx::healthy("zip-bytes");
    let r = build(&f.input());
    let bytes = zip_bytes(&r).unwrap();
    let mut z = zip::ZipArchive::new(std::io::Cursor::new(bytes)).unwrap();
    assert_eq!(z.len(), r.files.len());
    for (name, data) in &r.files {
        let mut got = Vec::new();
        std::io::Read::read_to_end(&mut z.by_name(name).unwrap(), &mut got).unwrap();
        assert_eq!(&got, data, "{name}");
    }
}

/// OptiScaler next to the game (an upscaler with its own overlay, inbox 80): one Info finding with what Kiln's overlay
/// does next to it, its ini in the zip, nothing found when it is not there.
#[test]
fn optiscaler_is_named_with_what_kilns_overlay_does() {
    let f = Fx::healthy("optiscaler");
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=auto\n");
    let r = build(&f.input());
    assert!(!r.findings.iter().any(|x| x.id == "optiscaler"), "its ini alone is no OptiScaler: {:#?}", r.findings);
    f.w("winmm.dll", crate::pe::build_test_dll(&["timeGetTime"], b"OptiScaler.ini"));
    let r = build(&f.input());
    assert_eq!(ids(&r), Vec::<&str>::new(), "an Info finding only: {}", r.summary);
    let x = finding(&r, "optiscaler");
    assert!(x.text.contains("OptiScaler is installed (winmm.dll)") && x.text.contains("steps aside"), "{}", x.text);
    assert!(r.summary.contains("Graphics tool: OptiScaler (winmm.dll): Kiln's overlay drawing steps aside"), "{}", r.summary);
    assert!(r.summary.contains("winmm.dll        OptiScaler"), "{}", r.summary);
    assert!(file(&r, "game/OptiScaler.ini").is_some_and(|t| t.contains("OverlayMenu=auto")));
    assert!(file(&r, "game/OptiScaler.log").is_none() && r.errors.is_empty(), "no log: nothing, no error: {:?}", r.errors);
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=false\n");
    let r = build(&f.input());
    assert!(finding(&r, "optiscaler").text.contains("draws next to it"));
    assert!(r.summary.contains("Graphics tool: OptiScaler (winmm.dll): Kiln's overlay draws next to it (its own menu and frame generation are off"), "{}", r.summary);
    // Inbox 80: its menu off, frame generation set: Kiln steps aside, and the finding says why
    f.w("OptiScaler.ini", "[FrameGen]\r\nFGInput=upscaler\r\nFGOutput=fsrfg\r\n[Menu]\r\nOverlayMenu=false\r\n");
    let r = build(&f.input());
    let x = finding(&r, "optiscaler");
    assert!(x.text.contains("frame generation is set") && x.text.contains("steps aside"), "{}", x.text);
    assert!(r.summary.contains("Graphics tool: OptiScaler (winmm.dll): Kiln's overlay drawing steps aside"), "{}", r.summary);
    // Nexus 301 (DreamStare): "Draw Kiln's overlay anyway" on next to frame generation: kiln.ui tries and its drawing turns
    // off at the first frame, so the summary does not say the overlay is drawn
    f.w("kiln/kiln.json", br#"{"ui": {"overlay": "on"}}"#);
    let r = build(&f.input());
    assert!(r.summary.contains("Graphics tool: OptiScaler (winmm.dll): Kiln's overlay cannot draw next to its frame generation (set in OptiScaler.ini), \
                                though kiln.json ui.overlay \"on\" tries") && !r.summary.contains("is drawn anyway"), "{}", r.summary);
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=auto\n");
    let r = build(&f.input());
    assert!(r.summary.contains("Graphics tool: OptiScaler (winmm.dll): Kiln's overlay is drawn anyway"), "its menu only: the switch draws: {}", r.summary);
    f.rm("kiln/kiln.json");
    // the DLL as it really is: ReShade's texts first, its own later (29.17 named it "ReShade (text reshade)")
    let mut text = b"ReShade 6.4 reshade64.dll ".to_vec();
    text.extend(std::iter::repeat_n(0u8, 2048));
    text.extend("OptiScaler.ini".encode_utf16().flat_map(|c| c.to_le_bytes()));
    f.w("winmm.dll", crate::pe::build_test_dll(&["timeGetTime"], &text));
    let r = build(&f.input());
    assert!(r.summary.contains("winmm.dll        OptiScaler") && !r.summary.contains("winmm.dll        ReShade"), "{}", r.summary);
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=false\n");
    // its log can grow large (debug level): only its tail, within a log's budget, as for the other tools' logs
    let old = "[info] an earlier line of OptiScaler's log\n";
    f.w("OptiScaler.log", old.repeat(SMALL_LOG_MAX as usize / old.len() + 1) + "[info] HookDevice: the newest line\n");
    let r = build(&f.input());
    let log = file(&r, "game/OptiScaler.log").expect("its log is in the zip");
    assert!(log.starts_with("... (older lines left out") && log.len() as u64 <= SMALL_LOG_MAX + 200, "{}", log.len());
    assert!(log.contains("the newest line"));
    // a Linux folder is case sensitive: the files under their names on disk
    std::fs::remove_file(f.game.join("OptiScaler.ini")).unwrap();
    std::fs::rename(f.game.join("OptiScaler.log"), f.game.join("optiscaler.log")).unwrap();
    f.w("optiscaler.ini", "[menu]\noverlaymenu=false\n");
    let r = build(&f.input());
    assert!(finding(&r, "optiscaler").text.contains("draws next to it"));
    assert!(file(&r, "game/optiscaler.ini").is_some_and(|t| t.contains("overlaymenu=false")), "{:?}", r.files.iter().map(|x| &x.0).collect::<Vec<_>>());
    assert!(file(&r, "game/optiscaler.log").is_some() && r.errors.is_empty(), "{:?}", r.errors);
}

// The state files of Kiln's deliberate stops (roster, the mods' NPCs and quests not built) go into the zip whole, the
// next start's .last copies too: a support thread can tell which stop it was (dev.29).
#[test]
fn stop_state_files_are_in_the_report() {
    let f = Fx::healthy("stops");
    let names = ["roster-refused.json", "content-refused.json", "content-refused.last.json"];
    for n in names {
        f.w(&format!("kiln/state/{n}"), br#"{"format":1,"refused":true,"exitCode":19203,"unixExitStatus":3,"mods":["cs-good"]}"#);
    }
    let r = build(&f.input());
    for n in names {
        assert!(file(&r, &format!("game/kiln/state/{n}")).is_some_and(|t| t.contains("cs-good")), "{n} missing");
    }
}

// the interpreter's launch plans and kiln-eml's ownership records (newest three of each) go in
#[test]
fn the_interpreters_launch_plans_and_ownership_records_are_in_the_report() {
    let f = Fx::healthy("sfi-plans");
    for i in 0..4 {
        f.w(&format!("kiln/launch-plans/plan-{i}.json"), format!(r#"{{"format":1,"planId":"plan-{i}"}}"#).as_bytes());
        let t = std::time::SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(1_700_000_000 + i * 60);
        std::fs::File::options().write(true).open(f.game.join(format!("kiln/launch-plans/plan-{i}.json"))).unwrap().set_modified(t).unwrap();
    }
    f.w("kiln/launch-plans/.tmp-plan.json", b"{}");
    f.w("kiln/eml/ownership/enshrouded.json", br#"{"format":1,"receipt":"r"}"#);
    let r = build(&f.input());
    for i in 1..4 {
        assert!(file(&r, &format!("game/kiln/launch-plans/plan-{i}.json")).is_some_and(|t| t.contains(&format!("plan-{i}"))), "plan-{i} missing");
    }
    assert!(file(&r, "game/kiln/launch-plans/plan-0.json").is_none(), "only the newest three plans");
    assert!(file(&r, "game/kiln/launch-plans/.tmp-plan.json").is_none());
    assert!(file(&r, "game/kiln/eml/ownership/enshrouded.json").is_some());
}

#[test]
fn a_test_build_names_its_channel_and_beta_number() {
    let f = Fx::healthy("channel");
    let mut input = f.input();
    input.tool = "kiln-launcher 0.2.0-dev.29 beta 3".into();
    input.channel = Some(ReportChannel { build: "beta".into(), beta: Some(3), follows: "beta".into() });
    let r = build(&input);
    assert!(r.summary.contains("Channel:       Beta, test build 3 (follows Beta)"), "{}", r.summary);
    assert!(r.short.contains("kiln-launcher 0.2.0-dev.29 beta 3;"), "{}", r.short);
    assert!(r.short.contains("Channel: Beta, test build 3 (follows Beta)"), "{}", r.short);
    let json: serde_json::Value = serde_json::from_str(file(&r, "report.json").unwrap()).unwrap();
    assert_eq!(json["channel"], serde_json::json!({"build": "beta", "beta": 3, "follows": "beta"}));
    // a release build that follows the release; no channel (kilnctl): no line
    let words = ReportChannel { build: "dev".into(), beta: None, follows: "dev".into() }.words();
    assert_eq!(words, "Release (follows Release)");
    let r = build(&f.input());
    assert!(!r.summary.contains("Channel:"), "{}", r.summary);
    assert!(file(&r, "report.json").unwrap().contains("\"channel\": null"));
}

#[test]
fn addon_log_is_optional_bounded_and_redacted() {
    let f = Fx::healthy("addon-log");
    let absent = build(&f.input());
    assert!(file(&absent, "game/shroudlink_client.log").is_none());
    assert!(absent.errors.is_empty(), "{:?}", absent.errors);

    let old = "[1] old addon startup\n";
    let last = "[2] shroudlink client 0.8.0 starting (module 0x1234 Z:\\var\\home\\frostling\\addon.dll)\n\
                [3] native UI ready: fixture\n[4] ui: screen 0x04 page=false menu=4 open=0\n";
    f.w("shroudlink_client.log", old.repeat(SMALL_LOG_MAX as usize / old.len() + 1) + last);
    // Mod settings are not needed to diagnose initialization and stay private.
    f.w("shroudlink_keys.json", br#"{"mods":"K"}"#);
    f.w("shroudlink_mods_off.json", br#"["storage"]"#);
    let r = build(&f.input());
    let log = file(&r, "game/shroudlink_client.log").expect("the addon log must be collected");
    assert!(log.starts_with("... (older lines left out"));
    assert!(log.len() as u64 <= SMALL_LOG_MAX + 200);
    assert!(log.contains(r"<home>\addon.dll") && !log.contains("frostling"), "{log}");
    assert!(log.contains("native UI ready: fixture") && log.contains("menu=4"));
    assert!(!r.files.iter().any(|(n, _)| n.ends_with("shroudlink_keys.json") || n.ends_with("shroudlink_mods_off.json")));
    assert_eq!(std::fs::read_to_string(f.game.join("shroudlink_client.log")).unwrap(),
        old.repeat(SMALL_LOG_MAX as usize / old.len() + 1) + last, "collection is read-only");
}

/// netjunk's report (2026-11-20): Building Tools' own logs were in the game folder's listing only. Other mods' and
/// loaders' logs that sit in the game folder are in the zip now (Building Tools' BuildingTools.log and .prev.log,
/// ShroudLink's core shroudlink.log, Auto Loot Plus' auto-loot-plus.log): each optional, a bounded tail, redacted; their
/// settings files are not read.
#[test]
fn other_mods_logs_in_the_game_folder_are_optional_bounded_and_redacted() {
    let f = Fx::healthy("other-mod-logs");
    let names = ["BuildingTools.log", "BuildingTools.prev.log", "shroudlink.log", "auto-loot-plus.log"];
    let absent = build(&f.input());
    for n in names {
        assert!(file(&absent, &format!("game/{n}")).is_none(), "{n}");
    }
    assert!(absent.errors.is_empty(), "{:?}", absent.errors);

    let old = "[1] old line\n";
    for n in names {
        f.w(n, old.repeat(SMALL_LOG_MAX as usize / old.len() + 1) + &format!("[2] {n} last line (Z:\\var\\home\\frostling\\x.dll)\n"));
    }
    f.w("BuildingTools.ini", "[Keys]\nSecretSetting=1\n");
    let r = build(&f.input());
    for n in names {
        let log = file(&r, &format!("game/{n}")).unwrap_or_else(|| panic!("{n} must be collected"));
        assert!(log.starts_with("... (older lines left out") && log.len() as u64 <= SMALL_LOG_MAX + 200, "{n}: {} bytes", log.len());
        assert!(log.contains(&format!("{n} last line")) && log.contains(r"<home>\x.dll") && !log.contains("frostling"), "{n}: {log}");
    }
    assert!(!r.files.iter().any(|(n, _)| n.ends_with("BuildingTools.ini")), "a mod's settings stay out");
}

/// ewabsgm's ATE wheel reports (2026-12-04): Advanced Terrain Edit's Q + wheel reads the wheel with its own Windows mouse
/// hook, which Kiln never sees; whether that hook was on and saw the game in front is only in ATE's own log, in a folder of
/// its own next to the game (AdvancedTerrainEdit/AdvancedTerrainEdit.log, and its crash log). Both are in the zip now when
/// present: optional, a bounded tail, redacted, a player's file to leave out, never through a linked folder; its
/// settings and blueprints stay out.
#[test]
fn advanced_terrain_edits_own_logs_are_in_the_report() {
    let f = Fx::healthy("ate-logs");
    let absent = build(&f.input());
    assert!(!absent.files.iter().any(|(n, _)| n.contains("AdvancedTerrainEdit")), "nothing without the folder");
    assert!(absent.errors.is_empty(), "{:?}", absent.errors);

    let old = "[1] old line\n";
    f.w("AdvancedTerrainEdit/AdvancedTerrainEdit.log", old.repeat(SMALL_LOG_MAX as usize / old.len() + 1)
        + "Selection: mouse hook on\nBlueprint: key hook saw Q down (game in front 0, placing 1) Z:\\var\\home\\frostling\\x\n");
    f.w("AdvancedTerrainEdit/AdvancedTerrainEdit_crash.log", "access violation at enshrouded.exe+0x10\n");
    f.w("AdvancedTerrainEdit/settings.json", r#"{"debug": false, "secret": 1}"#);
    f.w("AdvancedTerrainEdit/Blueprints/house.ateb", "blueprint");
    let r = build(&f.input());
    let log = file(&r, "game/AdvancedTerrainEdit/AdvancedTerrainEdit.log").expect("ATE's log is collected");
    assert!(log.starts_with("... (older lines left out") && log.len() as u64 <= SMALL_LOG_MAX + 200, "{} bytes", log.len());
    assert!(log.contains("game in front 0") && log.contains(r"<home>\x") && !log.contains("frostling"), "{log}");
    assert!(file(&r, "game/AdvancedTerrainEdit/AdvancedTerrainEdit_crash.log").is_some_and(|c| c.contains("access violation")));
    assert!(!r.files.iter().any(|(n, _)| (n.ends_with("settings.json") && n.contains("AdvancedTerrainEdit")) || n.contains("Blueprints")),
        "its settings and blueprints stay out: {:?}", r.files.iter().map(|(n, _)| n).collect::<Vec<_>>());
    assert_eq!(file_kind("game/AdvancedTerrainEdit/AdvancedTerrainEdit.log"), (FileGroup::Mods, "mod-log"));
    assert!(excludable("game/AdvancedTerrainEdit/AdvancedTerrainEdit.log"), "another mod's file: the player may leave it out");
}

/// The zip is posted in public: an AdvancedTerrainEdit folder that is a link (or a junction) to another place is not read.
#[test]
fn a_linked_advanced_terrain_edit_folder_is_not_followed() {
    let f = Fx::healthy("ate-linked");
    let outside = f.root.join("elsewhere/private");
    std::fs::create_dir_all(&outside).unwrap();
    std::fs::write(outside.join("AdvancedTerrainEdit.log"), "not ATE's log\n").unwrap();
    #[cfg(unix)] std::os::unix::fs::symlink(&outside, f.game.join("AdvancedTerrainEdit")).unwrap();
    #[cfg(windows)] crate::util::test_junction(&f.game.join("AdvancedTerrainEdit"), &outside);
    let r = build(&f.input());
    assert!(!r.files.iter().any(|(n, b)| n.contains("AdvancedTerrainEdit") || String::from_utf8_lossy(b).contains("not ATE's log")),
        "{:?}", r.files.iter().map(|(n, _)| n).collect::<Vec<_>>());
}

/// inbox 86: XHL-Core loaded a mod the profile had off, and the report had nothing of XHL-Core's own. Its log,
/// XHL-Native-Plugin-Host.log, written next to the DLL it runs as (the game's dinput8.dll, or Kiln's copy in
/// kiln/chain/<id>/), is in the zip now when it is there: bounded and redacted as Kiln's logs, never through a link.
#[test]
fn other_players_names_never_reach_any_file_of_the_report() {
    let f = Fx::healthy("players");
    f.w("kiln/logs/kiln.log", concat!(
        "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\n",
        "[I 11:00:00.100] [kiln] boot complete; handing control to the game\n",
        "[I 11:01:00.000] [kiln] net: Brimwyn (0x81) joined with Kiln 0.2.0-dev.22: 1 mod(s), 2 shared channel(s)\n",
        "[I 11:01:00.500] [service:kiln-players.dll] players: joined slot 1 entity 7 'Brimwyn' (steam 76561198000000002, admin 0, perms 0x1) [event 2]\n",
        "[I 11:02:00.000] [mod:chat-plus] welcome back, Brimwyn! mail brim@example.org, rcon password=hunter2, peer fe80::1c2d:3e4f\n",
        "[E 11:03:00.000] [kiln] net: peer Brimwyn: 12 drops in 10 s: kicking\n",
    ));
    f.w("shroudlink.log", "[1] shroudlink: client 2eaa65d2d4c437f9 is Ember Fox\n[2] world: client 2eaa65d2d4c437f9 is player 2 (Ember Fox)\n");
    f.w("kiln/state/last-server.json", br#"{"format":1,"server":{"id":"srv-1","name":"Ember Isles","address":"203.0.113.7:15636"},"players":[{"playerName":"Brimwyn","email":"brim@example.org"}]}"#);
    let r = build(&f.input());
    let mut all = r.summary.clone() + &r.short;
    for (n, b) in &r.files {
        let t = String::from_utf8_lossy(b);
        for secret in ["Brimwyn", "Ember Fox", "brim@example.org", "hunter2", "fe80::1c2d", "76561198000000002", "203.0.113.7"] {
            assert!(!t.contains(secret), "{n} holds {secret}: {t}");
        }
        all.push_str(&t);
    }
    let log = file(&r, "game/kiln/logs/kiln.log").unwrap();
    assert!(log.contains("net: <player> (0x81) joined") && log.contains("welcome back, <player>!") && log.contains("password=<redacted>")
        && log.contains("<email>") && log.contains("peer <ip>"), "{log}");
    assert!(file(&r, "game/shroudlink.log").unwrap().contains("is player 2 (<player>)"));
    assert!(file(&r, "game/kiln/state/last-server.json").unwrap().contains("Ember Isles"), "the server keeps its name");
    assert!(r.summary.contains("(<player>)") && r.summary.contains("<email>"), "summary.txt says what was replaced");
}

#[test]
fn xhl_cores_own_log_is_collected_where_it_runs_from() {
    let f = Fx::healthy("xhl-core-log");
    let absent = build(&f.input());
    assert!(!absent.files.iter().any(|(n, _)| n.ends_with("XHL-Native-Plugin-Host.log")), "nothing without XHL-Core");
    assert!(absent.errors.is_empty(), "{:?}", absent.errors);

    let old = "[XHL-Native-Host] an older line\n";
    let last = "[XHL-Native-Host] loaded plugin: BuildingTools 0.34.0 (Z:\\var\\home\\frostling\\Enshrouded\\mods\\building-tools)\n";
    f.w("kiln/chain/xhl-core/xhl-core.dll", b"MZ");
    f.w("kiln/chain/xhl-core/XHL-Native-Plugin-Host.log", old.repeat(SMALL_LOG_MAX as usize / old.len() + 1) + last);
    f.w("XHL-Native-Plugin-Host.log", "[XHL-Native-Host] core: DirectInput8Create is forwarded to System32 dinput8.dll.\n");
    // the copy of another profile without a log, and a folder that is no mod id: nothing, no error
    f.w("kiln/chain/xhl-core-old/xhl-core.dll", b"MZ");
    f.w("kiln/chain/Not An Id/XHL-Native-Plugin-Host.log", "not read\n");
    let r = build(&f.input());
    let log = file(&r, "game/kiln/chain/xhl-core/XHL-Native-Plugin-Host.log").expect("Kiln's copy's log is in the zip");
    assert!(log.starts_with("... (older lines left out") && log.len() as u64 <= SMALL_LOG_MAX + 200, "bounded");
    assert!(log.contains("loaded plugin: BuildingTools 0.34.0") && log.contains(r"<home>\Enshrouded") && !log.contains("frostling"), "{log}");
    assert!(file(&r, "game/XHL-Native-Plugin-Host.log").is_some_and(|l| l.contains("forwarded to System32")), "the game's own XHL-Core's log");
    let xhl: Vec<&str> = r.files.iter().map(|(n, _)| n.as_str()).filter(|n| n.ends_with("XHL-Native-Plugin-Host.log")).collect();
    assert_eq!(xhl.len(), 2, "{xhl:?}");
    assert!(r.errors.is_empty(), "{:?}", r.errors);
    #[cfg(unix)]
    {
        // a link in place of the log or of the copy's folder is not followed
        let secret = f.root.join("secret.log");
        std::fs::write(&secret, "SECRET\n").unwrap();
        f.rm("XHL-Native-Plugin-Host.log");
        #[cfg(unix)] std::os::unix::fs::symlink(&secret, f.game.join("XHL-Native-Plugin-Host.log")).unwrap();
        #[cfg(unix)] std::os::unix::fs::symlink(f.root.join("elsewhere"), f.game.join("kiln/chain/linked")).unwrap();
        std::fs::create_dir_all(f.root.join("elsewhere")).unwrap();
        std::fs::write(f.root.join("elsewhere/XHL-Native-Plugin-Host.log"), "SECRET\n").unwrap();
        let r = build(&f.input());
        assert!(!r.files.iter().any(|(_, b)| String::from_utf8_lossy(b).contains("SECRET")), "a link was followed");
        assert!(file(&r, "game/kiln/chain/linked/XHL-Native-Plugin-Host.log").is_none());
    }
}

/// GitHub issue 39: a player's "slow motion" report could not be told apart from the save cycle because the zip had no
/// tick-stats.jsonl (Kiln's per-minute step times, rewritten at every game start). It is in the zip now: the newest lines,
/// whole, within [`TICK_STATS_MAX`].
#[test]
fn tick_stats_are_collected_newest_lines_whole_and_bounded() {
    let f = Fx::healthy("tick-stats");
    let absent = build(&f.input());
    assert!(file(&absent, "game/kiln/logs/tick-stats.jsonl").is_none());
    assert!(absent.errors.is_empty(), "{:?}", absent.errors);

    let line = |t: &str, rate: f64| format!(
        "{{\"time\":\"2026-11-15T{t}\",\"world\":\"server\",\"steps\":3580,\"rate\":{rate:.2},\"clock_rate\":59.67,\
         \"step_ms\":{{\"p50\":4.120,\"p99\":9.870,\"max\":2310.500}},\"pre_ms\":{{\"p50\":0.0210,\"p99\":0.0900,\"max\":0.300}},\
         \"post_ms\":{{\"p50\":0.0110,\"p99\":0.0500,\"max\":0.200}},\"interval_ms\":{{\"p50\":16.67,\"p99\":33.40,\"max\":2402.10}},\
         \"subs\":{{\"pre\":12,\"post\":9}}}}\n");
    let old = line("22:45:00", 59.67);
    // issue #49: the newest line carries a tasks object; the collector keeps it whole like the rest
    let base = line("00:33:00", 24.46);
    let last = format!(
        "{},\"tasks\":{{\"window\":{{\"id\":7,\"span_ms\":60000.0,\"age_ms\":0.0}},\"pool\":{{\"workers\":3,\"long_running\":1,\"queue_max\":12}},\"owners\":[{{\"owner\":\"kiln-auto-loot\",\"queued\":{{\"current\":0,\"max\":4}},\"running\":{{\"current\":1,\"max\":2}},\"completed\":120,\"faulted\":0,\"cancelled\":2,\"cpu_ms\":830.5,\"wall_ms\":910.2,\"longest_ms\":44.1,\"longest_name\":\"loot-scan\",\"queued_too_long\":0,\"running_too_long\":0,\"queue_full\":0,\"unload_blocked\":0}}],\"apply\":{{\"applied\":96,\"deferred\":3,\"cancelled\":0,\"ms\":4.2,\"owner_budget_stops\":1,\"step_budget_stops\":0,\"owners_served\":1,\"backlog\":0}},\"hops\":{{\"refused\":0}}}}}}\n",
        base.strip_suffix("}\n").unwrap());
    let n = TICK_STATS_MAX as usize / old.len() + 50;
    f.w("kiln/logs/tick-stats.jsonl", old.repeat(n) + &last);
    let r = build(&f.input());
    let t = file(&r, "game/kiln/logs/tick-stats.jsonl").expect("tick-stats.jsonl must be in the report");
    assert!(t.len() as u64 <= TICK_STATS_MAX + 200, "{}", t.len());
    let mut lines = t.lines();
    assert!(lines.next().is_some_and(|l| l.starts_with("... (older lines left out")), "a cut file says so first");
    let rest: Vec<&str> = lines.collect();
    assert!(rest.len() > 100, "{}", rest.len());
    for l in &rest {
        serde_json::from_str::<serde_json::Value>(l).unwrap_or_else(|e| panic!("every line after the note is whole JSON ({e}): {l}"));
    }
    assert_eq!(rest.last().copied(), Some(last.trim_end()), "the newest line is kept");
    let parsed = crate::logs::tick_stats(rest.last().unwrap());
    assert_eq!(parsed[0].tasks.as_ref().map(|t| (t.window.as_ref().and_then(|w| w.id), t.owners[0].completed)), Some((Some(7), 120)),
        "the kept line's tasks object still parses, old fields with it");
    assert_eq!(std::fs::read_to_string(f.game.join("kiln/logs/tick-stats.jsonl")).unwrap(), old.repeat(n) + &last, "collection is read-only");
    // a short file whole, without the note
    f.w("kiln/logs/tick-stats.jsonl", last.clone());
    let r = build(&f.input());
    assert_eq!(file(&r, "game/kiln/logs/tick-stats.jsonl"), Some(last.as_str()));
}

/// manage-import F9: the addon log sits in the game root, where no Kiln component writes; a link planted there (by a
/// hand-extracted archive) must not put the file it points at into the report the player posts.
#[cfg(unix)]
#[test]
fn a_link_at_the_addon_log_is_not_followed() {
    let f = Fx::healthy("addon-log-link");
    let secret = f.root.join("outside/id_ed25519");
    std::fs::create_dir_all(secret.parent().unwrap()).unwrap();
    std::fs::write(&secret, "-----BEGIN OPENSSH PRIVATE KEY-----\nSECRETKEYBYTES\n-----END OPENSSH PRIVATE KEY-----\n").unwrap();
    #[cfg(unix)] std::os::unix::fs::symlink(&secret, f.game.join("shroudlink_client.log")).unwrap();
    let r = build(&f.input());
    for (name, bytes) in &r.files {
        assert!(!String::from_utf8_lossy(bytes).contains("SECRETKEYBYTES"), "{name} holds the link's target");
    }
    assert!(file(&r, "game/shroudlink_client.log").is_none(), "{:?}", file(&r, "game/shroudlink_client.log"));
    assert!(r.errors.iter().any(|e| e.contains("shroudlink_client.log")), "say why it was left out: {:?}", r.errors);
}

#[test]
fn not_installed_and_foreign_dinput8() {
    let f = Fx::new("noinstall");
    f.w("enshrouded.exe", b"MZ");
    let r = build(&f.input());
    assert!(finding(&r, "not-installed").text.contains("not installed"));
    assert!(!ids(&r).contains(&"not-loaded"), "no Kiln, so nothing to load");
    // another engine's DLL at dinput8.dll, with and without Kiln's receipt
    f.w("dinput8.dll", crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    let r = build(&f.input());
    assert!(finding(&r, "proxy-not-kiln").text.contains("EML"), "{:?}", r.findings);
    let h = Fx::healthy("foreign");
    assert!(!ids(&build(&h.input())).contains(&"proxy-not-kiln"));
    h.w("dinput8.dll", crate::pe::build_test_dll(&["DirectInput8Create"], b"dinput8-chain.ini"));
    let r = build(&h.input());
    assert!(finding(&r, "proxy-not-kiln").text.contains("another mod's installer"), "{:?}", r.findings);
}

#[test]
fn files_missing_or_changed_against_the_receipt() {
    let f = Fx::healthy("files");
    f.rm("kiln/kiln-core.dll");
    f.w("kiln/Kiln.Host.dll", b"host bytes, patched");
    let r = build(&f.input());
    let m = finding(&r, "files-missing");
    assert!(m.text.contains("kiln/kiln-core.dll") && m.text.contains("antivirus"), "{}", m.text);
    assert!(!m.text.contains("Kiln.Host.dll"));
    assert!(finding(&r, "files-changed").text.contains("kiln/Kiln.Host.dll"));
}

/// Inbox 92 (a player on Windows 11): an antivirus held kiln-greeneye.dll while Kiln installed it, the install failed with
/// "Access is denied. (os error 5)" and was undone, and the report said only "Kiln is not installed". launcher.log had the
/// cause: the report now says it (`install-blocked`), until an install works (a newer receipt).
#[test]
fn an_install_windows_refused_a_dll_of_is_a_finding_until_an_install_works() {
    let f = Fx::new("blocked");
    f.w("enshrouded.exe", b"MZ");
    let log = f.root.join("data/logs/launcher.log");
    std::fs::create_dir_all(log.parent().unwrap()).unwrap();
    // a 0.2.0-dev.29.18 launcher's lines: the error's detail after its words (this test's folder is a Linux path, so
    // the words alone would not count: 5 is no refusal there; blocked.rs has the Windows lines of older launchers)
    let failed = |at: &str, game: &Path| format!(
        "{at} task: runtime_install-2-6afe1f10 started: Install Kiln 0.2.0-dev.29.18\n\
         {at} task: runtime_install-2-6afe1f10 failed: [permission] installing {}/kiln/plugins/kiln-greeneye.dll: Access is denied. (os error 5) \
         {{\"blocked\":{{\"osError\":5,\"path\":\"kiln/plugins/kiln-greeneye.dll\"}}}} (last step: installed kiln/plugins/kiln-flame.dll)\n\
         {at} update: automatic check (dev): up to date (frostdev.io)\n", game.display());
    std::fs::write(&log, failed("2026-11-18T21:10:08Z", &f.game)).unwrap();
    let r = build(&f.input());
    let b = finding(&r, "install-blocked");
    assert_eq!(b.level, Level::Problem);
    assert!(b.text.starts_with("A Kiln install in this game folder (Install Kiln 0.2.0-dev.29.18, 2026-11-18T21:10:08Z) failed because Windows denied access to kiln/plugins/kiln-greeneye.dll (os error 5), and no install has worked since."), "{}", b.text);
    assert!(b.text.contains("An antivirus or another program may be blocking the file"), "{}", b.text);
    assert!(ids(&r).contains(&"not-installed"), "the receipt's own finding stays: {:?}", ids(&r));
    assert!(r.summary.contains("kiln-greeneye.dll (os error 5)") && r.short.contains("kiln-greeneye.dll (os error 5)"), "{}", r.short);
    assert!(file(&r, "launcher/launcher.log").is_some_and(|t| t.contains("os error 5")), "the raw line stays in the log");
    // another game folder's failure is not this one's
    std::fs::write(&log, failed("2026-11-18T21:10:08Z", &f.root.join("EnshroudedServer"))).unwrap();
    assert!(!ids(&build(&f.input())).contains(&"install-blocked"));

    // Kiln installed: a failed update after the receipt is found, one before it is over (an install worked since)
    let h = Fx::healthy("blocked-update");
    let log = h.root.join("data/logs/launcher.log");
    std::fs::create_dir_all(log.parent().unwrap()).unwrap();
    std::fs::write(&log, failed("2026-11-18T21:10:08Z", &h.game)).unwrap();
    assert_eq!(ids(&build(&h.input())), ["install-blocked"]);
    std::fs::write(&log, failed("2026-11-09T21:10:08Z", &h.game)).unwrap();
    assert_eq!(ids(&build(&h.input())), Vec::<&str>::new());
}

#[test]
fn kiln_did_not_load() {
    // the game ran (its log is there) and Kiln's proxy never wrote anything
    let f = Fx::healthy("notloaded");
    f.rm("kiln/state/boot.json");
    f.rm("kiln/logs/proxy.log");
    let r = build(&f.input());
    assert!(finding(&r, "not-loaded").text.contains("never started"), "{:?}", r.findings);
    // under Proton without the override: the advice comes with it
    let mut i = f.input();
    i.install = Some(f.install(Platform::Proton));
    let r = build(&i);
    let n = finding(&r, "not-loaded");
    assert!(n.text.contains("launch options") && n.text.contains(crate::game::DLL_OVERRIDE_ADVICE), "{}", n.text);
    // If the dinput8 override is already present, don't recommend setting it again.
    let prefix = f.root.join("pfx");
    std::fs::create_dir_all(&prefix).unwrap();
    std::fs::write(prefix.join("user.reg"), "[Software\\\\Wine\\\\DllOverrides]\n\"dinput8\"=\"native,builtin\"\n").unwrap();
    i.install.as_mut().unwrap().prefix = Some(prefix);
    let r = build(&i);
    let n = finding(&r, "not-loaded");
    assert!(n.text.contains("Check Steam's launch options for Enshrouded (WINEDLLOVERRIDES) and the Proton version."), "{}", n.text);
    assert!(!n.text.contains("try this fallback") && !n.text.contains(crate::game::DLL_OVERRIDE_ADVICE), "{}", n.text);
    // a launch from the launcher after the last boot.json
    let g = Fx::healthy("stale");
    let old = SystemTime::now() - std::time::Duration::from_secs(3600);
    std::fs::File::options().write(true).open(g.game.join("kiln/state/boot.json")).unwrap().set_modified(old).unwrap();
    let dirs = DataDirs::at(g.root.join("data"));
    std::fs::create_dir_all(dirs.installs()).unwrap();
    std::fs::write(dirs.installs().join("c7a3e1f0-2b4d-4e6f-8a9b-0c1d2e3f4a5b.launch.json"),
        format!(r#"{{"fingerprint":"kms1:x","mode":"profile","launched":"{}"}}"#, crate::util::now_rfc3339())).unwrap();
    let r = build(&g.input());
    assert!(finding(&r, "not-loaded").text.contains("did not load Kiln"), "{:?}", r.findings);
    // a fresh boot after the launch: fine
    std::fs::File::options().write(true).open(g.game.join("kiln/state/boot.json")).unwrap().set_modified(SystemTime::now() + std::time::Duration::from_secs(60)).unwrap();
    assert!(!ids(&build(&g.input())).contains(&"not-loaded"));
}

/// KR-YNQZ (31.11, 2026-11-26): the last start from the launcher ended in Kiln's early plugins (ShroudForge preparing,
/// 1.2 s in), and the game no longer ran when the report was written. kiln.log and progress.json name that start's
/// process; there was no boot.json. The report said "did not load Kiln: boot.json is missing. Check that dinput8.dll in
/// the game folder is Kiln's and that no antivirus blocks it": a wrong cause and wrong advice, Kiln had loaded. That
/// start's progress.json says how far it got. The fixtures are that report's progress.json and kiln.log.
#[test]
fn a_start_that_ended_while_kiln_was_starting_did_load_kiln() {
    const PROGRESS: &str = include_str!("../tests/fixtures/kr-ynqz/progress.json");
    const LOG: &str = include_str!("../tests/fixtures/kr-ynqz/kiln.log");
    let f = Fx::healthy("kr-ynqz-boot");
    f.rm("kiln/state/boot.json");
    f.w("kiln/logs/kiln.log", LOG);
    let dirs = DataDirs::at(f.root.join("data"));
    std::fs::create_dir_all(dirs.installs()).unwrap();
    let launch = |at: &str| std::fs::write(dirs.installs().join("c7a3e1f0-2b4d-4e6f-8a9b-0c1d2e3f4a5b.launch.json"),
        format!(r#"{{"fingerprint":"kms1:x","mode":"profile","launched":"{at}"}}"#)).unwrap();
    launch("2026-11-26T15:25:06Z");
    // no progress.json: nothing says Kiln loaded
    assert!(finding(&build(&f.input()), "not-loaded").text.contains("did not load Kiln: boot.json is missing"));
    f.w("kiln/state/progress.json", PROGRESS);
    let r = build(&f.input());
    let n = finding(&r, "not-loaded");
    assert_eq!(n.level, Level::Problem);
    assert_eq!(n.text, "The last start from the launcher (2026-11-26T15:25:06Z) loaded Kiln (pid 18264), but the game ended before \
        Kiln finished starting: its last step, 1.2 s in, was \"Running the early plugins (ShroudForge, 3 of 5)\" \
        (kiln/state/progress.json), and boot.json is missing.");
    // an older boot.json: said as before
    f.boot(None);
    let old = SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(1_795_700_000);
    std::fs::File::options().write(true).open(f.game.join("kiln/state/boot.json")).unwrap().set_modified(old).unwrap();
    assert!(finding(&build(&f.input()), "not-loaded").text.ends_with("and boot.json is older (2026-11-26T13:33:20Z)."), "{:?}", build(&f.input()).findings);
    f.rm("kiln/state/boot.json");
    // a progress.json of an earlier start (over 30 s before the launch) says nothing about this one
    launch("2026-11-26T15:30:00Z");
    assert!(finding(&build(&f.input()), "not-loaded").text.contains("did not load Kiln: boot.json is missing"));
}

#[test]
fn unknown_build_and_safe_idle() {
    let f = Fx::healthy("build");
    let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));
    f.boot(Some("build abc is not verified (no build record) and policy is verified-only"));
    let r = build(&f.input());
    // the launcher's words for it (Play, the Settings row): the same sentence
    assert!(finding(&r, "unknown-build").text.starts_with(&crate::direct::unknown_build_sentence(&sha[..8])), "{}", finding(&r, "unknown-build").text);
    assert!(finding(&r, "safe-idle").text.contains("no build record"));
    assert!(r.short.contains("known to Kiln: no"), "{}", r.short);
}

#[test]
fn engine_stood_aside_and_loader_in_folder() {
    let f = Fx::healthy("aside");
    f.w("kiln/state/eml.json", br#"{"pid":1,"phase":"done","mods":[{"id":"HoardersHelper","state":"loaded"}]}"#);
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"own-loader") && !ids(&r).contains(&"loader-in-folder"));
    // EML's own dbghelp.dll next to the game: on Windows it always runs
    f.w("dbghelp.dll", crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    let r = build(&f.input());
    let l = finding(&r, "loader-in-folder");
    assert_eq!(l.level, Level::Warning, "Windows always loads it");
    assert!(l.text.starts_with("dbghelp.dll is EML"), "{}", l.text);
    let mut i = f.input();
    i.install = Some(f.install(Platform::Proton));
    assert_eq!(finding(&build(&i), "loader-in-folder").level, Level::Info, "Proton needs an override for it");
    // the plugin saw it and stood aside: one finding, from what the plugin wrote
    f.profile(serde_json::json!(false), serde_json::json!({"eml": [{"id": "e", "path": "x"}]}));
    f.w("kiln/state/eml.json", br#"{"pid":1,"phase":"aside","aside":"dbghelp.dll is loaded","reason":"dbghelp.dll is loaded: EML's own loader patched the game files this start","mods":[]}"#);
    let r = build(&f.input());
    let o = finding(&r, "own-loader");
    assert!(o.text.contains("kiln-eml") && o.text.contains("EML mods in the profile"), "{}", o.text);
    assert!(!ids(&r).contains(&"loader-in-folder"));
    assert!(r.summary.contains("dbghelp.dll"));
}

/// Player report 2026-11-17 (Holster Toggle, Steam Deck): a modified EML loader next to the game is named as one, with
/// what its own code does, and under Proton the finding says that without the override that code does not run either.
#[test]
fn a_modified_eml_loader_in_the_folder_is_named_with_its_own_code() {
    let f = Fx::healthy("modified-eml");
    f.w("dbghelp.dll", crate::pe::build_test_dll(&["MiniDumpWriteDump"],
        b"EML_LOG_FILE_PATH crates\\mod-loader-runtime\\src\\native\\holster.rs m182-holster m182_native.json"));
    let l = finding(&build(&f.input()), "loader-in-folder").text.clone();
    assert!(l.starts_with("dbghelp.dll is a modified EML loader with code of its own (a weapon holster hotkey; settings in \
        m182_native.json). On Windows the game always loads it"), "{l}");
    assert!(!l.contains("Without that override"), "Windows has no override: {l}");
    let mut i = f.input();
    i.install = Some(f.install(Platform::Proton));
    let l = finding(&build(&i), "loader-in-folder").text.clone();
    assert!(l.contains("Under Wine or Proton it loads only with a DLL override for that name") && l.ends_with("Without that override \
        neither EML nor its own code runs from it, and Kiln runs the EML mods' data part itself."), "{l}");
}

/// PepegaJedi's report of 21 Nov 2026: EMF's own loader chained on purpose (kiln/chain.ini [chain] names it), kiln-emf
/// stood aside, and EMF's core ran the EMF mods. The finding said "problem", which read as a failure: it is info, that is
/// how the setup works. A problem stays a problem: a profile mod EMF cannot see, or EMF's core gone idle.
#[test]
fn emf_running_its_own_mods_through_its_chained_loader_is_info() {
    let state = |idle: &str, lua: &str| format!(r#"{{"format":1,"plugin":"kiln-emf","steppedAside":true,"emfIdle":"{idle}",
        "steppedAsideReason":"EMF's loader is loaded (E:\\Enshrouded\\kiln\\chain\\emf-dinput8.dll), it starts EMF and its mods",
        "mods":[{{"id":"mage_skills","status":"own-loader","reason":"runs under EMF's own loader"}},
                {{"id":"lua","status":"{lua}","reason":"..."}},
                {{"id":"clock","status":"disabled","reason":"switched off in the profile"}}]}}"#);
    let f = Fx::healthy("emf-own-loader");
    f.w("kiln/state/emf.json", state("", "own-loader").as_bytes());
    let o = finding(&build(&f.input()), "own-loader").clone();
    assert_eq!(o.level, Level::Info, "{}", o.text);
    assert!(o.text.starts_with("EMF runs its own mods; that's how this setup works.") && o.text.contains("emf-dinput8.dll"), "{}", o.text);
    // a profile mod EMF does not see: a problem, named
    f.w("kiln/state/emf.json", state("", "not-loaded").as_bytes());
    let o = finding(&build(&f.input()), "own-loader").clone();
    assert_eq!(o.level, Level::Problem, "{}", o.text);
    assert!(o.text.contains("1 EMF mod of the profile is not in emf\\mods") && o.text.contains(": lua.") && !o.text.contains("mage_skills"), "{}", o.text);
    // EMF's core idle: no EMF mod ran at all
    f.w("kiln/state/emf.json", state("EMF's core went idle on this game build: no EMF mod runs", "own-loader").as_bytes());
    let o = finding(&build(&f.input()), "own-loader").clone();
    assert_eq!(o.level, Level::Problem, "{}", o.text);
    assert!(o.text.contains("went idle") && o.text.contains("kiln/chain.ini"), "{}", o.text);
}

/// A player's report of 16 Nov 2026 (Steam Deck, shroudlink's singleplayer package 0.8.1): its client addon, chained
/// from the Library, loaded the `shroudlink_core.dll` an older hand installation had left next to the game, and
/// kiln-shroudlink stood aside for it. The finding names that file and keeps the addon, which draws the MODS tab.
#[test]
fn shroudlink_aside_for_a_core_its_addon_loaded_names_the_core() {
    let f = Fx::healthy("sl-core");
    f.profile(serde_json::json!(false), serde_json::json!({"shroudlink": [{"id": "expeditions", "path": "x"}]}));
    f.w("kiln/state/shroudlink.json", br#"{"format":1,"plugin":"kiln-shroudlink","steppedAside":true,
        "corePath":"S:\\steamapps\\common\\Enshrouded\\shroudlink_core.dll",
        "steppedAsideReason":"shroudlink's own core runs in this process (S:\\steamapps\\common\\Enshrouded\\shroudlink_core.dll); its mods in shroudlink_mods/ load there",
        "mods":[{"id":"expeditions","status":"not-loaded","reason":"..."}]}"#);
    let r = build(&f.input());
    let o = finding(&r, "own-loader");
    assert!(o.text.contains(r"S:\steamapps\common\Enshrouded\shroudlink_core.dll") && o.text.contains("MODS tab"), "{}", o.text);
}

#[test]
fn shroudlink_aside_names_a_chained_core_instead_of_the_game_root() {
    let f = Fx::healthy("sl-chain-core");
    f.w("kiln/state/shroudlink.json", br#"{"format":1,"steppedAside":true,
        "corePath":"S:\\Enshrouded\\kiln\\chain\\shroudlink_core.dll",
        "steppedAsideReason":"own core S:\\Enshrouded\\kiln\\chain\\shroudlink_core.dll",
        "mods":[]}"#);
    let r = build(&f.input());
    let o = finding(&r, "own-loader");
    assert!(o.text.contains(r"S:\Enshrouded\kiln\chain\shroudlink_core.dll"), "{}", o.text);
    assert!(!o.text.contains("Remove shroudlink_core.dll from the game folder") && !o.text.contains("client addon loaded"), "{}", o.text);
}

#[test]
fn shroudlink_aside_without_a_core_path_does_not_guess_from_the_reason() {
    let f = Fx::healthy("sl-unknown-core");
    f.w("kiln/state/shroudlink.json", br#"{"format":1,"steppedAside":true,
        "steppedAsideReason":"another core claimed first; could be shroudlink_core.dll", "mods":[]}"#);
    let r = build(&f.input());
    let o = finding(&r, "own-loader");
    assert!(!o.text.contains("Remove shroudlink_core.dll from the game folder") && !o.text.contains("client addon loaded"), "{}", o.text);
}

/// kiln#201 (7 Dec 2026): the summary said "kiln-shroudtopia stood aside at the last start: Shroudtopia's own loader runs in the
/// game" and no such loader ran: that start had no Shroudtopia mod, kiln-shroudtopia stayed idle and wrote no state file, and
/// the file there was the one of a start 40 minutes before. A state file written before the last start began says nothing
/// about it (the Engines list still shows it, marked); one that start wrote does. boot.json: `bootStarted` 16:03:14, or, in
/// an older Kiln's, `written` less `bootMs`.
#[test]
fn an_engine_state_file_from_an_earlier_start_is_not_the_last_starts() {
    let f = Fx::healthy("old-engine-state");
    let boot = |extra: serde_json::Value| {
        let mut b = serde_json::json!({"format": 1, "kiln": "0.2.0-dev.32.26", "pid": 8460, "written": "2026-12-07T16:03:21Z", "bootMs": 6818.1,
            "side": "client", "exe": {"name": "enshrouded.exe", "verified": true}, "policy": "verified-only", "hooks": true,
            "profile": {"mode": "active", "id": "my-mods", "generation": 3}, "paths": {}, "chain": [], "plugins": [], "errors": []});
        b.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
        f.w("kiln/state/boot.json", serde_json::to_vec(&b).unwrap());
    };
    let aside = |at: i64| format!(r#"{{"format":1,"plugin":"kiln-shroudtopia","steppedAside":true,"updatedUnixMs":{at},"mods":[],
        "steppedAsideReason":"Shroudtopia's loader is loaded (S:\\Kiln\\library\\native\\shroudtopia\\shroudtopia.dll)"}}"#);
    let (before, during) = (1796657037923_i64, 1796659401160_i64); // 15:23:57Z, 16:03:21Z
    for extra in [serde_json::json!({"bootStarted": "2026-12-07T16:03:14.606Z"}), serde_json::json!({})] {
        boot(extra.clone());
        f.w("kiln/state/shroudtopia.json", aside(before).as_bytes());
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "own-loader") && !r.summary.contains("kiln-shroudtopia stood aside"), "{extra}: {:#?}", r.findings);
        let n = finding(&r, "engine-state-old");
        assert!(n.level == Level::Info && n.text.starts_with("kiln-shroudtopia's state file is from an earlier start (written 2026-12-07T15:23:57Z"), "{}", n.text);
        assert!(r.summary.contains("from an earlier start"), "{}", r.summary);
        // that start's own file
        f.w("kiln/state/shroudtopia.json", aside(during).as_bytes());
        let r = build(&f.input());
        assert!(finding(&r, "own-loader").text.starts_with("kiln-shroudtopia stood aside at the last start: "), "{extra}");
        assert!(!r.findings.iter().any(|x| x.id == "engine-state-old"), "{extra}");
    }
    // the idle start's own file (kiln-shroudtopia 1.0.0, dev.32.28): the plugin did not step aside, and says why it ran nothing
    boot(serde_json::json!({"bootStarted": "2026-12-07T16:03:14.606Z"}));
    f.w("kiln/state/shroudtopia.json", format!(r#"{{"format":1,"plugin":"kiln-shroudtopia","steppedAside":false,"status":"idle",
        "reason":"no Shroudtopia mods (profile 'my-mods': 0 listed)","updatedUnixMs":{during},"mods":[]}}"#).as_bytes());
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"own-loader") && !r.findings.iter().any(|x| x.id == "engine-state-old"), "{:#?}", r.findings);
    assert!(r.summary.contains("kiln-shroudtopia   idle: no Shroudtopia mods"), "{}", r.summary);
    // a failure in a file of an earlier start is not "failed at the last start"; a file without a time is the last start's, as before
    let failed = |at: &str| format!(r#"{{"format":1,"plugin":"kiln-greeneye","status":"running","steppedAside":false{at},"mods":[{{"id":"sit","status":"failed","reason":"did not start"}}]}}"#);
    f.w("kiln/state/greeneye.json", failed(r#","updatedUnixMs":1796657037923"#).as_bytes());
    assert!(!ids(&build(&f.input())).contains(&"mod-failed"));
    f.w("kiln/state/greeneye.json", failed("").as_bytes());
    assert!(ids(&build(&f.input())).contains(&"mod-failed"));
    // a boot.json with no start time and no `bootMs`: `written` alone is not when the start began (the plugins write before
    // it), so a file 3 s older is not taken as an earlier start's
    f.w("kiln/state/greeneye.json", b"{}");
    boot(serde_json::json!({"bootMs": null}));
    f.w("kiln/state/shroudtopia.json", aside(during - 3000).as_bytes());
    let r = build(&f.input());
    // (the profile lists no Shroudtopia mod, so the stood-aside finding is a note: `ids` leaves notes out)
    assert!(r.findings.iter().any(|x| x.id == "own-loader") && !r.findings.iter().any(|x| x.id == "engine-state-old"), "{:#?}", r.findings);
}

/// A player's report of 13 Nov 2026 (Steam Deck): Kiln hosted ShroudForge, kiln-eml stood aside for it as designed, and
/// the summary said "EML's own loader runs in the game" as a problem. No such loader ran. `Fx::healthy`'s boot.json
/// names pid 412: the two state files are of the last start when they name it too.
#[test]
fn eml_aside_for_hosted_shroudforge_is_no_own_loader() {
    const WHY: &str = "ShroudForge owns startup asset patching and runs EML packages in its mods folder";
    const BOOT: u32 = 412;
    let eml = |pid: u32, aside: &str, mods: &str| format!(r#"{{"pid":{pid},"phase":"aside","aside":"{aside}","mods":[{mods}]}}"#);
    let sf = |pid: u32, mode: &str| format!(r#"{{"pid":{pid},"mode":"{mode}","source":"installed","runtime":"running"}}"#);
    let on = r#"{"id":"a","state":"own-loader","reason":"runs under ShroudForge (hosted by Kiln): its ShroudForge switch is on"}"#;
    let f = Fx::healthy("eml-under-sf");
    f.w("kiln/state/shroudforge.json", sf(BOOT, "hosted").as_bytes());
    f.w("kiln/state/eml.json", eml(BOOT, WHY, on).as_bytes());
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"own-loader"), "{:?}", ids(&r));
    let n = finding(&r, "eml-under-shroudforge");
    assert_eq!(n.level, Level::Info);
    assert!(n.text.starts_with("kiln-eml handed your 1 EML pack to Kiln's ShroudForge at the last start: "), "{}", n.text);
    assert!(!r.summary.contains("EML's own loader runs in the game"), "{}", r.summary);
    // a mod ShroudForge has switched off, and one that is not in its folder: these did not run, and that is the finding
    let off = format!(r#"{on},{{"id":"b","state":"off-in-shroudforge","reason":"x"}},{{"id":"c","state":"not-loaded","reason":"y"}},{{"id":"d","state":"disabled"}}"#);
    f.w("kiln/state/eml.json", eml(BOOT, WHY, &off).as_bytes());
    let r = build(&f.input());
    let n = finding(&r, "eml-under-shroudforge");
    assert_eq!(n.level, Level::Warning);
    assert!(n.text.starts_with("2 EML mods of the profile did not run") && n.text.contains(": b, c. "), "{}", n.text);
    assert!(!ids(&r).contains(&"own-loader"));
    // a server without a profile (dev.30.3): the drop-ins nothing runs are no mods of the profile
    let dropins = r#"{"id":"e","source":"game-mods","state":"off-in-shroudforge","reason":"x"},{"id":"f","source":"kiln-dropin","state":"not-loaded","reason":"y"}"#;
    f.w("kiln/state/eml.json", eml(BOOT, WHY, dropins).as_bytes());
    let r = build(&f.input());
    let n = finding(&r, "eml-under-shroudforge");
    assert!(n.level == Level::Warning && n.text.starts_with("2 EML mods did not run") && n.text.contains(": e, f. "), "{}", n.text);
    // EML's own loader in a start where Kiln hosts ShroudForge too: still the own-loader problem
    f.profile(serde_json::json!(false), serde_json::json!({"eml": [{"id": "a", "path": "x"}]}));
    f.w("kiln/state/eml.json", eml(BOOT, "dbghelp.dll is loaded", on).as_bytes());
    assert!(ids(&build(&f.input())).contains(&"own-loader"));
    // ShroudForge's file of that start says it ran by itself: kiln-eml handed the pack to ShroudForge, not Kiln's; the
    // own loader that ran is ShroudForge's (its own finding), never EML's
    f.w("kiln/state/eml.json", eml(BOOT, WHY, on).as_bytes());
    f.w("kiln/state/shroudforge.json", sf(BOOT, "self-hosted").as_bytes());
    let r = build(&f.input());
    let n = finding(&r, "eml-under-shroudforge");
    assert!(n.text.starts_with("kiln-eml handed your 1 EML pack to ShroudForge at the last start: "), "{}", n.text);
    assert!(!r.summary.contains("EML's own loader runs"), "{}", r.summary);
    let own: Vec<&str> = r.findings.iter().filter(|x| x.id == "own-loader").map(|x| x.text.as_str()).collect();
    assert!(!own.is_empty() && own.iter().all(|t| t.starts_with("kiln-shroudforge stood aside at the last start: ShroudForge's own loader")), "{own:#?}");
}

/// KR-YNQZ (31.11, 2026-11-26): Kiln hosted ShroudForge and kiln-eml handed all 8 EML packs to it, but the report was
/// written before ShroudForge's state file (the start had not finished; no boot.json either). The summary said "kiln-eml
/// stood aside at the last start: EML's own loader runs in the game", a problem, in a start with no such loader. kiln-eml's
/// own file says whom it stood aside for (only Kiln's ShroudForge plugin gives that reason) and kiln.log names the last
/// start's process: the two are enough. The fixtures are that report's eml.json and kiln.log.
#[test]
fn eml_handed_to_hosted_shroudforge_before_its_state_file_is_said_so() {
    const EML: &str = include_str!("../tests/fixtures/kr-ynqz/eml.json");
    const LOG: &str = include_str!("../tests/fixtures/kr-ynqz/kiln.log");
    let f = Fx::healthy("kr-ynqz");
    std::fs::remove_file(f.game.join("kiln/state/boot.json")).unwrap();
    f.w("kiln/state/eml.json", EML.as_bytes());
    f.w("kiln/logs/kiln.log", LOG.as_bytes());
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"own-loader"), "{:?}", ids(&r));
    assert!(!r.summary.contains("EML's own loader runs"), "{}", r.summary);
    let n = finding(&r, "eml-under-shroudforge");
    assert_eq!(n.level, Level::Info);
    assert!(n.text.starts_with("kiln-eml handed your 8 EML packs to Kiln's ShroudForge at the last start: "), "{}", n.text);
    // the file of another start than the one kiln.log names: what it says, and that it is not the last start's; never
    // EML's own loader, which nothing here shows
    f.w("kiln/state/eml.json", EML.replace("\"pid\": 18264", "\"pid\": 9100").as_bytes());
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"own-loader") && !r.summary.contains("EML's own loader runs"), "{}", r.summary);
    let n = finding(&r, "eml-under-shroudforge");
    assert_eq!(n.level, Level::Info);
    assert!(n.text.starts_with("kiln-eml's state file is of an earlier start (pid 9100) than the last one (pid 18264): in that start it \
        handed 8 EML packs to ShroudForge."), "{}", n.text);
    // EML's own loader (its reason names the DLL): still the own-loader problem
    f.profile(serde_json::json!(false), serde_json::json!({"eml": [{"id": "a", "path": "x"}]}));
    f.w("kiln/state/eml.json", EML.replace("ShroudForge owns startup asset patching and runs EML packages in its mods folder", "dbghelp.dll is loaded").as_bytes());
    let r = build(&f.input());
    assert!(ids(&r).contains(&"own-loader") && !ids(&r).contains(&"eml-under-shroudforge"), "{:?}", ids(&r));
}

/// 0.2.0-dev.31.12, a player's report: a folder of his own in ShroudForge's mods folder, of a mod his profile had off, ran
/// while the summary said "disabled: switched off in the profile". Skipped now when Kiln hosts ShroudForge; where nothing
/// could skip it, kiln-eml's row says it runs (`own-loader`) and the summary has a warning naming it. A skipped row is no
/// finding.
#[test]
fn a_mod_that_is_off_but_ran_from_the_players_own_folder_is_a_warning() {
    const WHY: &str = "ShroudForge owns startup asset patching and runs EML packages in its mods folder";
    let f = Fx::healthy("off-but-runs");
    f.w("kiln/state/shroudforge.json", br#"{"pid":412,"mode":"hosted","source":"installed","runtime":"running",
        "profileOff":[{"id":"glide-boost","package":"glide-boost","path":"S:\\mods\\glide-boost","own":true,"skipped":false}]}"#);
    let row = |state: &str, reason: &str| format!(r#"{{"pid":412,"phase":"aside","aside":"{WHY}","mods":[{{"id":"quiver-slots","state":"{state}","reason":"{reason}"}}]}}"#);
    f.w("kiln/state/eml.json", row("own-loader", "runs under ShroudForge (hosted by Kiln) although it is off in the profile: it is your own folder S:/mods/quiver-slots").as_bytes());
    let r = build(&f.input());
    let n = finding(&r, "off-but-runs");
    assert_eq!(n.level, Level::Warning);
    assert!(n.text.contains("quiver-slots") && n.text.contains("ran at the last start although the profile has"), "{}", n.text);
    assert!(r.findings.iter().any(|x| x.id == "off-but-runs" && x.text.contains("glide-boost")), "{:?}", ids(&r));
    // skipped: nothing to warn about
    f.w("kiln/state/eml.json", row("disabled", "quiver-slots is off in the profile: your own folder S:/mods/quiver-slots is skipped this start; Kiln leaves its files as they are").as_bytes());
    f.w("kiln/state/shroudforge.json", br#"{"pid":412,"mode":"hosted","source":"bundled","runtime":"running",
        "profileOff":[{"id":"glide-boost","package":"glide-boost","path":"S:\\mods\\glide-boost","own":true,"skipped":true}]}"#);
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"off-but-runs"), "{:?}", ids(&r));
}

/// Review (0.2.0-dev.31.12): `off-but-runs` is about a folder of the player's own. Kiln's copy that runs although the
/// profile has its mod off (switched on in the game's menu since the last activation) is Kiln's, and the next Play
/// switches it off: the finding must not call it "a folder of the player's own, which Kiln never writes into".
#[test]
fn kilns_own_copy_that_ran_although_off_is_no_players_own_folder_finding() {
    const WHY: &str = "ShroudForge owns startup asset patching and runs EML packages in its mods folder";
    let f = Fx::healthy("off-but-runs-copy");
    f.w("kiln/state/shroudforge.json", br#"{"pid":412,"mode":"hosted","source":"installed","runtime":"running",
        "profileOff":[{"id":"stack-copy","package":"stack-copy","path":"S:\\mods\\stack-copy","own":false,"skipped":false}]}"#);
    f.w("kiln/state/eml.json", format!(r#"{{"pid":412,"phase":"aside","aside":"{WHY}","mods":[{{"id":"stack-tweaks","state":"own-loader",
        "reason":"runs under ShroudForge (hosted by Kiln) although it is off in the profile: ShroudForge's switch is on in Kiln's copy S:/mods/stack-tweaks, and this ShroudForge runtime takes no skip list from Kiln. Press Play in the Kiln launcher (or activate the profile again): Kiln then takes its copy out (or switches it off)"}}]}}"#).as_bytes());
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"off-but-runs"), "{:?}", r.findings.iter().filter(|x| x.id == "off-but-runs").collect::<Vec<_>>());
}

/// Review of the 31.12 bundle: compat-aside-truth's plugins (emf.json, greeneye.json, shroudtopia.json, flame.json) name
/// their rows' state `status`, and say "runs (your own folder …; …) although it is off in the profile: …". Those are a
/// player's own folders: `off-but-runs`. Their "runs (Kiln's copy … is still there; …)" rows are Kiln's copy, which the next
/// Play takes out: no finding.
#[test]
fn an_own_loader_status_row_of_the_players_own_folder_is_off_but_runs_and_kilns_copy_is_not() {
    let f = Fx::healthy("off-but-runs-compat");
    f.w("kiln/state/emf.json", br#"{"format":1,"plugin":"kiln-emf","mods":[{"id":"mage_skills","status":"own-loader",
        "reason":"runs (your own folder E:/Enshrouded/emf/mods/mage_skills; EMF's own switch is on) although it is off in the profile: EMF's own loader runs this start and reads only <game>/emf/mods, not the profile, and Kiln never changes a folder you put there. To turn it off in EMF: enabled=0 in emf/config/mage_skills.ini"}]}"#);
    f.w("kiln/state/flame.json", br#"{"status":"running","mods":[{"name":"BiggerTorch","status":"own-loader",
        "reason":"runs (your own folder E:/Enshrouded/mods/BiggerTorch; Flame's own loader has no switch) although it is off in the profile: Flame's own loader runs this start and reads only <game>/mods, not the profile, and Kiln never changes a folder you put there. To turn it off in Flame: move the folder"}]}"#);
    f.w("kiln/state/greeneye.json", br#"{"status":"running","mods":[{"id":"fast-swim","status":"own-loader",
        "reason":"runs (Kiln's copy E:/Enshrouded/greeneye/fast-swim is still there; Greeneye Loader's own switch is on) although it is off in the profile: Greeneye Loader's own loader runs this start and reads only <game>/greeneye, not the profile. Activate the profile again in the Kiln launcher to take Kiln's copy out, or enabled false in that mod.json"}]}"#);
    let r = build(&f.input());
    let warned: Vec<&str> = r.findings.iter().filter(|x| x.id == "off-but-runs").map(|x| x.text.as_str()).collect();
    assert!(warned.iter().any(|t| t.contains("mage_skills")), "{warned:?}");
    assert!(warned.iter().any(|t| t.contains("BiggerTorch")), "{warned:?}");
    assert!(!warned.iter().any(|t| t.contains("fast-swim")), "Kiln's copy is no player's own folder: {warned:?}");
    assert!(r.findings.iter().filter(|x| x.id == "off-but-runs").all(|x| x.level == Level::Warning));
    // switched off in the loader too: nothing ran, nothing to warn about
    f.w("kiln/state/emf.json", br#"{"format":1,"plugin":"kiln-emf","mods":[{"id":"mage_skills","status":"disabled",
        "reason":"switched off in the profile; your own folder E:/Enshrouded/emf/mods/mage_skills is in <game>/emf/mods too, and EMF's own loader keeps it off as well (enabled=0 in its ini)"}]}"#);
    f.w("kiln/state/flame.json", br#"{"status":"running","mods":[]}"#);
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"off-but-runs"), "{:?}", r.findings.iter().filter(|x| x.id == "off-but-runs").collect::<Vec<_>>());
}

/// Review of the 31.12 bundle: an off native mod whose DLL the player also chained (native.json `chainProxy`, kiln-core's
/// step 3b) ran its DllMain before the profile was read: `off-but-runs` names it; without `chainProxy` nothing ran.
#[test]
fn an_off_native_mod_that_loads_as_a_chain_proxy_is_off_but_runs() {
    let f = Fx::healthy("off-but-runs-native");
    let native = |proxy: &str| format!(r#"{{"format":1,"pid":412,"written":"2026-11-25T11:00:01Z","policy":"always","mods":[
        {{"id":"fps-unlock","state":"disabled","reason":"disabled in the profile, but its DLL fpsunlock.dll loads all the same as a chain proxy","chainProxy":{proxy}}},
        {{"id":"clock","state":"disabled","reason":"disabled in the profile"}}]}}"#);
    f.w("kiln/state/native.json", native(r#""E:/Enshrouded/kiln/chain/fps-unlock-dinput8.dll""#).as_bytes());
    let r = build(&f.input());
    let n = finding(&r, "off-but-runs");
    assert_eq!(n.level, Level::Warning);
    assert!(n.text.starts_with("1 native mod ran at the last start although it is off: fps-unlock.") && n.text.contains("chain proxy")
        && !n.text.contains("clock"), "{}", n.text);
    f.w("kiln/state/native.json", native("null").as_bytes());
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"off-but-runs"), "{:?}", ids(&r));
}

/// Review of 6a78171d: two files of one OLDER start said "hosted" and "aside for ShroudForge" while neither plugin ran
/// in the last start; and a file without a pid stood for any start. Neither proves anything about the last start, so
/// neither says the last start was fine. KR-YNQZ (26 Nov): nor do they show EML's own loader, which the own-loader
/// finding claimed: such a file now says what it does show (the start it is of) and that it says nothing about the last
/// one. kiln-eml's file of the last start (its pid is kiln.log's last boot) speaks for that start by itself: only Kiln's
/// ShroudForge plugin gives that reason, and ShroudForge's file may not be written yet, or be of an older start.
#[test]
fn state_files_of_another_start_do_not_stand_for_the_last_one() {
    const WHY: &str = "ShroudForge owns startup asset patching and runs EML packages in its mods folder";
    let f = Fx::healthy("eml-under-sf-stale");
    let said = |sf: &str, eml: &str| {
        f.w("kiln/state/shroudforge.json", sf.as_bytes());
        f.w("kiln/state/eml.json", eml.as_bytes());
        let r = build(&f.input());
        assert!(!ids(&r).contains(&"own-loader") && !r.summary.contains("EML's own loader runs"), "{}", r.summary);
        finding(&r, "eml-under-shroudforge").text.clone()
    };
    let sf = |pid: &str| format!(r#"{{{pid}"mode":"hosted","source":"bundled"}}"#);
    let eml = |pid: &str| format!(r#"{{{pid}"phase":"aside","aside":"{WHY}","mods":[]}}"#);
    let last = |t: String| t.starts_with("kiln-eml handed the EML packs to Kiln's ShroudForge at the last start: ");
    let other = |t: String, of: &str| t.starts_with(&format!("kiln-eml's state file is of {of}: in that start it handed its EML packs to \
        ShroudForge. It says nothing about the last start."));
    assert!(last(said(&sf(r#""pid":412,"#), &eml(r#""pid":412,"#))), "the last start's pair is the hosted case");
    assert!(other(said(&sf(r#""pid":7,"#), &eml(r#""pid":7,"#)), "an earlier start (pid 7) than the last one (pid 412)"), "an older start's pair");
    assert!(other(said(&sf(r#""pid":412,"#), &eml(r#""pid":7,"#)), "an earlier start (pid 7) than the last one (pid 412)"), "kiln-eml's file is older");
    assert!(other(said(&sf(r#""pid":412,"#), &eml("")), "a start it does not name (no pid)"), "kiln-eml's file names no pid");
    // kiln-eml's file is the last start's: it speaks for it, whatever ShroudForge's file is of
    assert!(last(said(&sf(r#""pid":7,"#), &eml(r#""pid":412,"#))), "ShroudForge's file is older");
    assert!(last(said(&sf(""), &eml(r#""pid":412,"#))), "ShroudForge's file names no pid");
    // review of KR-YNQZ's fix: a later start (pid 500) is in kiln.log but got to no boot.json (it ended in its early
    // plugins, as KR-YNQZ's did): the pair of boot.json's start (412) is of the start before, not of the last one
    f.w("kiln/logs/kiln.log", "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\r\n\
        [I 11:00:00.100] [kiln] boot complete; handing control to the game\r\n\
        [I 12:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 500)\r\n");
    assert!(other(said(&sf(r#""pid":412,"#), &eml(r#""pid":412,"#)), "an earlier start (pid 412) than the last one (pid 500)"),
        "boot.json's pair, a later start in kiln.log");
}

/// Nexus report (11 Nov 2026, The Worst Map Mod): a Greeneye mod says what it found and patched only in its own log and
/// status file in its folder (unlock_map_markers.log, UnlockMapMarkers.status), not in kiln.log. The report carries
/// them, bounded and redacted, with Greeneye Loader's own loader.log; never the mod's settings.
#[test]
fn greeneye_mod_logs_are_in_the_report() {
    let f = Fx::healthy("greeneye-logs");
    // kiln-greeneye ran the mod from Kiln's copy in greeneye\ (and an older Kiln from a Library entry)
    let lib = f.root.join("data/library/greeneye/find/1.4.0+bbbbbbbb");
    std::fs::create_dir_all(&lib).unwrap();
    std::fs::write(lib.join("find.log"), "Find started from Z:\\var\\home\\frostling\\x\n").unwrap();
    f.w("kiln/state/greeneye.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "plugin": "kiln-greeneye", "status": "running", "steppedAside": false, "updatedUnixMs": 1,
        "mods": [
            {"id": "unlock-map-markers", "status": "started", "folder": format!("{}", f.game.join("greeneye/unlock-map-markers").display())},
            {"id": "find", "status": "started", "folder": format!("{}", lib.display())}]})).unwrap());
    f.w("greeneye/unlock-map-markers/mod.json", br#"{"id":"unlock-map-markers"}"#);
    let old = "[2026-11-11 09:00:00.000] old line\n";
    f.w("greeneye/unlock-map-markers/unlock_map_markers.log",
        old.repeat(GREENEYE_LOG_MAX as usize / old.len() + 1) + "[2026-11-11 10:00:00.000] ERROR: Failed to find signature for map_marker_type_quest_rumor_downgrade (frostling)\n");
    f.w("greeneye/unlock-map-markers/UnlockMapMarkers.status", "state=error_signature_not_found\npatched=0\n");
    f.w("greeneye/unlock-map-markers/minimap_config.ini", "[MinimapV2]\nSecretNote=frostling\n");
    f.w("greeneye/loader.log", "[10:00:00.000] Greeneye Loader 1.2.2 loaded as dbgcore.dll in enshrouded.exe (game)\n");
    f.w("kiln/logs/greeneye-loader.log", "[10:00:00.000] kiln-greeneye 1.0.0 (GreeneyeHost API 2) on the client\n");
    let r = build(&f.input());
    let log = file(&r, "greeneye-mods/unlock-map-markers/game/unlock_map_markers.log").expect("the mod's own log");
    assert!(log.starts_with("... (older lines left out") && log.len() as u64 <= GREENEYE_LOG_MAX + 200, "bounded");
    assert!(log.contains("Failed to find signature") && log.contains("(<user>)") && !log.contains("frostling"), "{log}");
    assert!(file(&r, "greeneye-mods/unlock-map-markers/game/UnlockMapMarkers.status").is_some_and(|t| t.contains("patched=0")));
    assert!(file(&r, "greeneye-mods/find/library/find.log").is_some_and(|t| t.contains("Find started") && !t.contains("frostling")), "a Library folder too");
    assert!(file(&r, "game/greeneye/loader.log").is_some_and(|t| t.contains("Greeneye Loader 1.2.2")));
    assert!(file(&r, "game/kiln/logs/greeneye-loader.log").is_some());
    assert!(!r.files.iter().any(|(n, _)| n.ends_with("minimap_config.ini")), "the mod's settings stay private");
    assert!(r.summary.contains("kiln-greeneye      running"), "the engine's word: {}", r.summary);
}

/// The zip is posted in public: a folder that kiln/state/greeneye.json names is read only inside the game's greeneye/
/// folder or the launcher's Library for Greeneye mods, resolved and without links. Anything else is left out, with a note.
#[test]
fn greeneye_logs_come_only_from_greeneyes_folders() {
    let f = Fx::healthy("greeneye-outside");
    let outside = f.root.join("elsewhere/private");
    std::fs::create_dir_all(&outside).unwrap();
    std::fs::write(outside.join("secret.log"), "not a mod's log\n").unwrap();
    std::fs::write(outside.join("mod.json"), r#"{"id":"x"}"#).unwrap();
    // a folder in greeneye/ that is a link to the same place
    std::fs::create_dir_all(f.game.join("greeneye")).unwrap();
    #[cfg(unix)] std::os::unix::fs::symlink(&outside, f.game.join("greeneye/linked")).unwrap();
    #[cfg(windows)] crate::util::test_junction(&f.game.join("greeneye/linked"), &outside);
    // and a Library path that climbs out of the Library
    std::fs::create_dir_all(f.root.join("data/library/greeneye")).unwrap();
    let climb = f.root.join("data/library/greeneye/../../../elsewhere/private");
    f.w("kiln/state/greeneye.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "plugin": "kiln-greeneye", "status": "running", "steppedAside": false, "updatedUnixMs": 1,
        "mods": [{"id": "outside", "status": "started", "folder": format!("{}", outside.display())},
                 {"id": "climb", "status": "started", "folder": format!("{}", climb.display())}]})).unwrap());
    let r = build(&f.input());
    assert!(!r.files.iter().any(|(n, b)| n.contains("secret") || String::from_utf8_lossy(b).contains("not a mod's log")),
        "{:?}", r.files.iter().map(|(n, _)| n).collect::<Vec<_>>());
    let note = r.findings.iter().find(|x| x.id == "greeneye-log-skipped").unwrap_or_else(|| panic!("{:#?}", r.findings));
    assert_eq!(note.level, Level::Info);
    assert!(note.text.contains("outside") && note.text.contains("climb") && note.text.contains("linked"), "{}", note.text);
}

/// Player report r1111 (Steam Deck, Proton without a dbgcore override): Greeneye's dbgcore.dll was in the folder but did
/// not start, kiln-greeneye said so and ran the mods; the report said kiln-greeneye "stands aside for it".
#[test]
fn a_loader_in_the_folder_that_did_not_start_is_not_said_to_have_made_kiln_stand_aside() {
    let f = Fx::healthy("greeneye-idle-loader");
    f.w("dbgcore.dll", crate::pe::build_test_dll(&["MiniDumpWriteDump"], b"Greeneye Loader 1.2.2"));
    let mut i = f.input();
    i.install = Some(f.install(Platform::Proton));
    // no state from this start: the note says what the loader would do
    let l = finding(&build(&i), "loader-in-folder").text.clone();
    assert!(l.contains("stands aside"), "{l}");
    // kiln-greeneye wrote at the last start (the process boot.json names, pid 412) that it did not step aside. It writes
    // in on_ready, seconds before the core writes boot.json after the CLR: its time says nothing about which start it is.
    f.w("kiln/state/greeneye.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "plugin": "kiln-greeneye", "status": "running", "steppedAside": false, "pid": 412, "updatedUnixMs": 1, "mods": []})).unwrap());
    let l = finding(&build(&i), "loader-in-folder").text.clone();
    assert!(!l.contains("stands aside") && l.contains("did not start at the last start") && l.contains("ran the Greeneye Loader mods itself"), "{l}");
    // a state file of another start (another process), however recent: what the loader would do
    let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_millis() as i64;
    f.w("kiln/state/greeneye.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "plugin": "kiln-greeneye", "status": "running", "steppedAside": false, "pid": 9, "updatedUnixMs": now, "mods": []})).unwrap());
    assert!(finding(&build(&i), "loader-in-folder").text.contains("stands aside"));
}

/// Review R8: the head of a JSON or INI game file is read only from the file itself, never through a link (a link at
/// `<game>/dinput8-chain.ini` put up to 1 MiB of its target into a zip players post in public).
#[test]
fn a_linked_game_file_is_not_followed() {
    let f = Fx::healthy("linked-head");
    let target = f.root.join("elsewhere/private.txt");
    std::fs::create_dir_all(target.parent().unwrap()).unwrap();
    std::fs::write(&target, "[Chain]\nnot the game's chain file, private text\n").unwrap();
    let link = f.game.join("dinput8-chain.ini");
    #[cfg(unix)] std::os::unix::fs::symlink(&target, &link).unwrap();
    #[cfg(windows)] crate::util::test_junction(&link, target.parent().unwrap());
    let r = build(&f.input());
    assert!(!r.files.iter().any(|(_, b)| String::from_utf8_lossy(b).contains("private text")), "the target is not in the report");
    assert!(r.errors.iter().any(|e| e.contains("dinput8-chain.ini") && e.contains("link")), "{:?}", r.errors);
}

/// Review R2: one Greeneye id with logs in two folders (the Library entry it runs from, and a copy that stays in
/// greeneye/) gave two zip entries of one name, and "Save report" failed with "Duplicate filename".
#[test]
#[cfg(feature = "zip")]
fn one_greeneye_id_in_two_folders_saves_as_a_zip() {
    let f = Fx::healthy("greeneye-two-folders");
    let lib = f.root.join("data/library/greeneye/unlock-map-markers/1.3.48+cccccccc");
    std::fs::create_dir_all(&lib).unwrap();
    std::fs::write(lib.join("unlock_map_markers.log"), "from the Library entry\n").unwrap();
    f.w("greeneye/unlock-map-markers/mod.json", br#"{"id":"unlock-map-markers"}"#);
    f.w("greeneye/unlock-map-markers/unlock_map_markers.log", "from the game folder copy\n");
    f.w("kiln/state/greeneye.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "plugin": "kiln-greeneye", "status": "running", "steppedAside": false, "pid": 412,
        "mods": [{"id": "unlock-map-markers", "status": "started", "folder": format!("{}", lib.display())}]})).unwrap());
    let r = build(&f.input());
    let out = f.root.join("report.zip");
    write_zip(&r, &out).expect("the report is saved");
    let mut a = zip::ZipArchive::new(std::fs::File::open(&out).unwrap()).unwrap();
    let names: Vec<String> = (0..a.len()).map(|i| a.by_index(i).unwrap().name().unwrap().to_string()).collect();
    let logs: Vec<&String> = names.iter().filter(|n| n.ends_with("unlock_map_markers.log")).collect();
    assert_eq!(logs.len(), 2, "{names:?}");
    assert!(file(&r, "greeneye-mods/unlock-map-markers/library/unlock_map_markers.log").is_some_and(|t| t.contains("from the Library entry")), "{names:?}");
    assert!(file(&r, "greeneye-mods/unlock-map-markers/game/unlock_map_markers.log").is_some_and(|t| t.contains("from the game folder copy")), "{names:?}");
}

/// Player report r1110: SET's powrprof.dll had been imported as a native mod (before the Library recognised loaders).
/// Kiln loaded it, kiln-set stood aside for it, and the report blamed "SET's own loader". It now names the native mod.
#[test]
fn native_mod_that_is_an_engines_own_loader() {
    let f = Fx::healthy("native-loader");
    let native = f.root.join("data/library/native/powrprof-00d1b1/0.0.0+abda29bc");
    std::fs::create_dir_all(&native).unwrap();
    std::fs::write(native.join("powrprof.dll"), crate::pe::build_test_dll(&["PowerGetActiveScheme"], b"VK_LAYER_SHROUDED_ENGINE_TWEAKS")).unwrap();
    f.profile(serde_json::json!(true), serde_json::json!({"native": [{"id": "powrprof-00d1b1", "version": "0.0.0", "path": native.display().to_string()}]}));
    // before a start: a warning
    let r = build(&f.input());
    let n = finding(&r, "native-loader");
    assert_eq!(n.level, Level::Warning);
    assert!(n.text.contains("native mod powrprof-00d1b1 is Shrouded Engine Tweaks's own loader (powrprof.dll)")
        && n.text.contains("Remove powrprof-00d1b1 from the profile"), "{}", n.text);
    // kiln-set stood aside for it: one problem that names the mod, not the generic own-loader finding
    f.w("kiln/state/set.json", br#"{"format":1,"plugin":"kiln-set","status":"stepped-aside","steppedAside":true,"reason":"a non-system powrprof.dll is loaded","mods":[]}"#);
    let r = build(&f.input());
    let n = finding(&r, "native-loader");
    assert_eq!(n.level, Level::Problem);
    assert!(n.text.starts_with("kiln-set stood aside at the last start: the profile's native mod powrprof-00d1b1"), "{}", n.text);
    assert!(!ids(&r).contains(&"own-loader"), "{:?}", ids(&r));
    // switched off in the profile: nothing to say
    f.profile(serde_json::json!(true), serde_json::json!({"native": [{"id": "powrprof-00d1b1", "version": "0.0.0", "path": native.display().to_string(), "enabled": false}]}));
    assert!(!ids(&build(&f.input())).contains(&"native-loader"));
}

/// kiln#201: the RU voice mod (Nexus 174) ships its own shroudtopia.dll, which kiln-shroudtopia took for Shroudtopia's
/// loader and stood aside for. The report called that a problem, and support told the player to switch the DLL off, which
/// broke the voice mod. A plugin that stood aside while the profile has no Shroudtopia mod switched on left nothing
/// unloaded: a note, and no advice to switch anything off. With Shroudtopia mods in the profile it is the problem it was.
#[test]
fn shroudtopia_aside_with_no_shroudtopia_mods_in_the_profile_is_a_note() {
    let f = Fx::healthy("st-aside-note");
    f.w("kiln/state/shroudtopia.json", br#"{"format":1,"plugin":"kiln-shroudtopia","steppedAside":true,
        "steppedAsideReason":"Shroudtopia's loader is loaded (S:\\Enshrouded\\shroudtopia.dll)","mods":[]}"#);
    let note = |f: &Fx| {
        let r = build(&f.input());
        let n = finding(&r, "own-loader").clone();
        assert_eq!(n.level, Level::Info, "{}", n.text);
        assert!(!ids(&r).contains(&"own-loader") && !r.summary.contains("own loader runs in the game"), "{}", r.summary);
        assert!(n.text.starts_with("kiln-shroudtopia stood aside at the last start: Shroudtopia's loader is loaded (")
            && n.text.contains("shroudtopia.dll") && n.text.contains("The profile has no Shroudtopia mods"), "{}", n.text);
        let lower = n.text.to_lowercase();
        assert!(!["switch", "remove", "delete", "disable", "turn"].iter().any(|w| lower.contains(w)), "no advice to switch it off: {}", n.text);
    };
    // the voice mod's player: the profile has Kiln mods and no Shroudtopia mod
    note(&f);
    // one that is switched off: nothing was left unloaded either
    f.profile(serde_json::json!(false), serde_json::json!({"shroudtopia": [{"id": "sa", "path": r"S:\library\sa", "enabled": false}]}));
    note(&f);
    // one that is on did not load through Kiln: the problem
    f.profile(serde_json::json!(false), serde_json::json!({"shroudtopia": [{"id": "sa", "path": r"S:\library\sa"}]}));
    let r = build(&f.input());
    let n = finding(&r, "own-loader");
    assert_eq!(n.level, Level::Problem);
    assert!(n.text.starts_with("kiln-shroudtopia stood aside at the last start: Shroudtopia's own loader runs in the game.")
        && n.text.contains("The Shroudtopia mods in the profile did not load through Kiln"), "{}", n.text);
    assert!(ids(&r).contains(&"own-loader"), "{:?}", ids(&r));
    // no profile file to say there is none: as before
    f.rm("kiln/profile.json");
    let r = build(&f.input());
    assert_eq!(finding(&r, "own-loader").level, Level::Problem);
}

/// The same for every engine: a player's Greeneye mods were in greeneye/ and Greeneye's own loader ran them, the profile had
/// none, and the report called that a problem with "the mods in the profile did not load".
#[test]
fn any_plugin_aside_with_none_of_its_mods_in_the_profile_is_a_note() {
    for key in ["greeneye", "flame", "set", "emf", "eml", "ember", "enshwick", "shroudlink", "dllmod", "shroudforge"] {
        let plugin = format!("kiln-{key}");
        let f = Fx::healthy(&format!("aside-none-{key}"));
        f.w(&format!("kiln/state/{key}.json"), format!(r#"{{"format":1,"plugin":"{plugin}","steppedAside":true,"status":"stepped aside",
            "corePath":"S:\\Enshrouded\\core.dll","steppedAsideReason":"its loader holds its claim","mods":[]}}"#).as_bytes());
        for mods in [serde_json::json!({}), serde_json::json!({key: [{"id": "a", "path": "x", "enabled": false}]})] {
            f.profile(serde_json::json!(false), mods);
            let r = build(&f.input());
            let n = finding(&r, "own-loader");
            assert_eq!(n.level, Level::Info, "{}", n.text);
            assert!(n.text.starts_with(&format!("{plugin} stood aside at the last start: its loader holds its claim. The profile has no ")), "{}", n.text);
            assert!(!r.summary.contains("did not load through Kiln"), "{}", r.summary);
        }
        f.profile(serde_json::json!(false), serde_json::json!({key: [{"id": "a", "path": "x"}]}));
        let r = build(&f.input());
        let n = finding(&r, "own-loader");
        assert!(n.level == Level::Problem && n.text.contains("did not load through Kiln"), "{}", n.text);
    }
}

#[test]
fn mods_in_the_game_folder_the_profile_skips() {
    let f = Fx::healthy("unlisted");
    f.w("kiln/mods/extra-mod/kiln.mod.json", br#"{"id":"extra-mod","version":"1.0.0","apiVersion":"0.2"}"#);
    f.w("kiln/mods/chat-plus/kiln.mod.json", br#"{"id":"chat-plus","version":"1.0.0","apiVersion":"0.2"}"#);
    f.w("kiln/mods/old-mod/.disabled", b"");
    f.w("mods/BiggerTorch/flame.json", br#"{}"#);
    // a second copy of the profile's mod, in a folder Kiln's mods aren't read from: the profile loads its own all the same
    f.w("mods/chat-plus/kiln.mod.json", br#"{"id":"chat-plus","version":"1.0.0","apiVersion":"0.2"}"#);
    let r = build(&f.input());
    let u = finding(&r, "unlisted-mods");
    assert!(u.text.contains("kiln/mods/extra-mod"), "{}", u.text);
    assert!(!u.text.contains("chat-plus"), "the profile lists it: {}", u.text);
    std::fs::remove_dir_all(f.game.join("mods/chat-plus")).unwrap();
    assert!(!u.text.contains("old-mod"), "switched off: {}", u.text);
    // every plugin follows `dropins` (dev.22): `false` reads no folder, Flame's included
    assert!(u.text.contains("mods/BiggerTorch"), "{}", u.text);
    // a list naming flame (what the launcher writes for a profile from before dev.22 without Flame mods): read
    f.profile(serde_json::json!(["flame"]), serde_json::json!({"kiln": [{"id": "chat-plus", "version": "1.0.0", "path": "x"}]}));
    let r = build(&f.input());
    let u = finding(&r, "unlisted-mods");
    assert!(u.text.contains("kiln/mods/extra-mod") && !u.text.contains("BiggerTorch"), "{}", u.text);
    // a list without flame: Flame's folder is not read, whether or not the profile has Flame mods
    f.profile(serde_json::json!(["kiln"]), serde_json::json!({"kiln": [], "flame": [{"id": "other", "path": "x"}]}));
    let r = build(&f.input());
    let u = finding(&r, "unlisted-mods");
    assert!(u.text.contains("mods/BiggerTorch") && !u.text.contains("extra-mod"), "{}", u.text);
    // drop-ins on: nothing is skipped
    f.profile(serde_json::json!(true), serde_json::json!({"kiln": [], "flame": [{"id": "other", "path": "x"}]}));
    assert!(!ids(&build(&f.input())).contains(&"unlisted-mods"));
    // legacy layout (no profile.json): every drop-in folder loads
    f.rm("kiln/profile.json");
    assert!(!ids(&build(&f.input())).contains(&"unlisted-mods"));
}

#[test]
fn report_and_game_folder_panel_agree() {
    let f = Fx::healthy("agree");
    f.w("kiln/mods/extra-mod/kiln.mod.json", br#"{"id":"extra-mod","version":"1.0.0","apiVersion":"0.2"}"#);
    f.w("mods/BiggerTorch/flame.json", br#"{}"#);
    f.profile(serde_json::json!(["kiln"]), serde_json::json!({"kiln": [], "flame": [{"id": "other", "path": "x"}]}));
    let r = build(&f.input());
    let u = finding(&r, "unlisted-mods");
    let file = crate::profile::read_game_profile(&f.game).unwrap().unwrap();
    let scan = crate::found::scan(&DataDirs::at(f.root.join("data")), &f.install(Platform::Windows), &profile_view(&file));
    for m in &scan.mods {
        assert_eq!(u.text.contains(&m.path), m.state == crate::found::FoundState::Off, "{} ({:?}): {}", m.path, m.state, u.text);
    }
    assert!(scan.mods.iter().any(|m| m.state == crate::found::FoundState::Loads), "{:?}", scan.mods);
}

#[test]
fn failed_mods_and_crash() {
    let f = Fx::healthy("failed");
    assert!(!ids(&build(&f.input())).contains(&"mod-failed"));
    f.w("kiln/state/mods.json", br#"{"format":1,"pid":412,"written":"2026-11-10T11:00:01Z","generation":3,"mods":[{"id":"chat-plus","state":"failed","reason":"missing dependency kiln.ui >= 2"}]}"#);
    f.w("kiln/state/flame.json", br#"{"status":"running","mods":[{"name":"BiggerTorch","status":"failed","error":"LoadLibrary 126"}]}"#);
    f.w("kiln/crash-reports/crash-20261110T110500Z.txt",
        "chat-plus faulted 5 times\n\n-- Tasks --\n  running thread=42 owner=\"kiln-auto-loot\" task=\"loot-scan\" handle=0x1234 started_ns=99 elapsed_ms=12.500 state=running\n");
    let r = build(&f.input());
    let m = finding(&r, "mod-failed");
    assert!(m.text.contains("missing dependency kiln.ui") && m.text.contains("BiggerTorch") && m.text.contains("LoadLibrary 126"), "{}", m.text);
    assert!(finding(&r, "crash").text.contains("crash-20261110T110500Z.txt"));
    let crash = file(&r, "game/kiln/crash-reports/crash-20261110T110500Z.txt").expect("the crash report is collected");
    assert!(crash.contains("-- Tasks --") && crash.contains("task=\"loot-scan\""), "the crash report's task lines are kept: {crash}");
}

/// KR-8AF9 (2026-12-06): a start that took two tries, the first closing after the game made its Vulkan device. Kiln's
/// overlay crash guard had the answer (the next start leaves the overlay's drawing off), but its record was not in the
/// report. It is collected, and the last start's section says what it holds.
#[test]
fn overlay_crash_guard_record_is_in_the_report() {
    let f = Fx::healthy("overlay-guard");
    assert!(!build(&f.input()).summary.contains("Overlay guard:"));
    f.w("kiln/state/overlay-start.guard", "5 1 3 3 1 0 0.2.0-dev.32.20 w2-1f2e\n");
    let r = build(&f.input());
    assert!(file(&r, "game/kiln/state/overlay-start.guard").is_some_and(|t| t.starts_with("5 1 3 3 1 0")), "the record is collected");
    assert!(r.summary.contains("Overlay guard: trying, stage device seen; 1 earlier close at device seen"), "{}", r.summary);
    f.w("kiln/state/overlay-start.guard", "5 2 3 3 1 0 0.2.0-dev.32.20 w2-1f2e\n");
    assert!(build(&f.input()).summary.contains("Overlay guard: guarded (drawing off for one start), stage device seen; 1 earlier close"));
    for text in ["", "garbage", "5 1 3 3 1", "6 1 3 3 1 0 - w2-none\n"] {
        f.w(OVERLAY_GUARD, text);
        let r = build(&f.input());
        assert!(r.summary.contains("Overlay guard: a record this launcher does not read"), "{text:?}: {}", r.summary);
        assert!(file(&r, "game/kiln/logs/kiln.log").is_some(), "a bad record never stops the report");
    }
}

/// The words and numeric values come from overlay_guard.h's Phase, Stage and encode, not the launcher's own state.
#[test]
fn overlay_guard_summary_covers_every_phase_and_stage() {
    for (phase, name) in ["complete", "trying", "guarded (drawing off for one start)", "retry",
        "locked (drawing off until the record is deleted)"].iter().enumerate() {
        for (stage, words) in ["before hooks", "hooks installed", "instance seen", "device seen", "swapchain created",
            "the overlay's first draw", "the game stalled after the overlay's first frame", "first frame presented"].iter().enumerate() {
            let text = format!("5 {phase} {stage} {stage} 0 0 0.2.0-dev.32.20 w2-1f2e\n");
            assert_eq!(overlay_guard_line(&text), format!("{name}, stage {words}"), "{text}");
        }
    }
    assert_eq!(overlay_guard_line("5 4 5 3 2 1 - w2-1f2e\n"),
        "locked (drawing off until the record is deleted), stage the overlay's first draw; 2 earlier close at device seen");
}

/// Older formats have fewer fields and a different numeric value for "first frame presented" (overlay_guard.h parse).
#[test]
fn overlay_guard_summary_reads_the_native_versions_without_misnaming_stages() {
    for text in ["1 0 5 5 1 w1-none\n", "2 0 5 5 1 1 w1-none\n", "3 0 5 5 1 0 - w2-none\n",
        "4 0 6 6 1 0 0.2.0-dev.30.2 w2-none\n", "5 0 7 7 1 0 0.2.0-dev.32.20 w2-none\n"] {
        assert_eq!(overlay_guard_line(text), "complete, stage first frame presented; 1 earlier close at first frame presented", "{text}");
    }
    assert_eq!(overlay_guard_line("4 1 5 5 0 0 0.2.0-dev.30.2 w2-none\n"), "trying, stage the overlay's first draw");
}

#[test]
fn overlay_guard_summary_rejects_partial_and_malformed_records() {
    let valid = "5 1 3 3 1 0 0.2.0-dev.32.20 w2-1f2e\n";
    let mut bad: Vec<String> = vec!["", " \n", "garbage", "5", "5 1 3 3", "5 1 3 3 1", "5 1 3 3 1 0",
        "5 1 3 3 1 0 0.2.0-dev.32.20", "1 1 3 3 1", "2 1 3 3 1 0", "3 1 3 3 1 0 -", "4 1 3 3 1 0 -"]
        .into_iter().map(str::to_string).collect();
    for (field, value) in [(0, "0"), (0, "6"), (1, "5"), (2, "8"), (3, "8"), (4, "3"), (5, "2")] {
        let mut fields: Vec<&str> = valid.split_whitespace().collect();
        fields[field] = value;
        bad.push(fields.join(" "));
    }
    for field in 0..6 {
        for value in ["no", "-1", "4294967296", "999999999999999999999999999999999999"] {
            let mut fields: Vec<&str> = valid.split_whitespace().collect();
            fields[field] = value;
            bad.push(fields.join(" "));
        }
    }
    bad.extend([format!("{valid}extra"), format!("5 1 3 3 1 0 {} w2-none\n", "k".repeat(65)),
        format!("5 1 3 3 1 0 - {}\n", "w".repeat(129)), "1 1 6 3 0 w1-none\n".into(),
        "4 1 7 3 0 0 - w2-none\n".into(), format!("{valid}{}", " ".repeat(512))]);
    let accepted: Vec<_> = bad.iter().filter(|text| overlay_guard_line(text) != "a record this launcher does not read").collect();
    assert!(accepted.is_empty(), "invalid records accepted as valid: {accepted:?}");
    // Boundaries that the native parser accepts must stay readable.
    assert_eq!(overlay_guard_line(&format!("5 1 3 3 0 1 {} {}\r\n", "k".repeat(64), "w".repeat(128))),
        "trying, stage device seen");
}

#[test]
fn overlay_guard_summary_rejects_an_oversized_file_even_with_a_valid_prefix() {
    let f = Fx::healthy("overlay-guard-oversized");
    let mut text = "5 1 3 3 0 0 - w2-none\n".to_string();
    text.push_str(&" ".repeat(512 - text.len()));
    f.w(OVERLAY_GUARD, &text);
    assert!(build(&f.input()).summary.contains("Overlay guard: trying, stage device seen"), "512 bytes is still valid");
    text.push(' ');
    f.w(OVERLAY_GUARD, &text);
    let r = build(&f.input());
    assert!(r.summary.contains("Overlay guard: a record this launcher does not read"), "{}", r.summary);
    assert!(file(&r, "game/kiln/logs/kiln.log").is_some(), "a bad record never stops the rest of the report");
}

/// (0.2.0-dev.32.36) `Redactor::off` (the launcher's MCP server, on this PC) replaces nothing, and the report it builds
/// can never be saved, zipped for an upload or posted; the same input with the usual redactor is redacted as before.
#[cfg(feature = "zip")]
#[test]
fn an_unredacted_report_is_never_written_or_sent() {
    let f = Fx::healthy("unredacted");
    f.w("kiln/logs/kiln.log", format!("I kiln: started from {HOME}/Games on frost-desk 192.168.1.20 steam 76561198012345678\n"));
    assert_eq!(redact("/var/home/frostling 192.168.1.20 password=hunter2", &Redactor::off()), "/var/home/frostling 192.168.1.20 password=hunter2");
    assert!(Redactor::off().is_off() && !Redactor::default().is_off() && !red(&f.root).is_off());
    let mut input = f.input();
    input.redactor = Some(Redactor::off());
    let open = build(&input);
    assert!(open.unredacted);
    let log = file(&open, "game/kiln/logs/kiln.log").unwrap();
    assert!(log.contains(HOME) && log.contains("192.168.1.20") && log.contains("76561198012345678"), "{log}");
    // its summary says so, and never that anything was replaced
    assert!(open.summary.contains(UNREDACTED_NOTE) && !open.summary.contains("are replaced") && !open.summary.contains("Replaced in every file"), "{}", open.summary);
    assert!(open.summary.contains("Never collected:"));
    assert!(zip_bytes(&open).is_err(), "an unredacted report is never zipped for an upload");
    let out = f.root.join("unredacted.zip");
    assert!(write_zip(&open, &out).is_err() && !out.exists(), "an unredacted report is never saved");
    assert!(public_json(&open).is_empty(), "nothing of it is posted");
    // nor saved through save_zip's fallbacks (not even an empty reserved file), nor copied as the summary
    assert!(shareable(&open).is_err());
    let places = SaveFolders { owned: f.root.join("state"), downloads: vec![f.root.join("Downloads")], home: Some(f.root.join("home")) };
    for dest in [SaveDestination::Chosen, SaveDestination::Automatic, SaveDestination::Downloads] {
        assert!(save_zip(&open, &out, dest, &places, |_| {}).is_err(), "{dest:?}");
    }
    for d in [&f.root.join("state"), &f.root.join("Downloads"), &f.root.join("home")] {
        assert!(!d.exists() || std::fs::read_dir(d).unwrap().next().is_none(), "{} holds a file", d.display());
    }
    assert!(!out.exists());
    // the support report itself (the usual redactor): redacted, and saved and sent as before
    let r = build(&f.input());
    assert!(!r.unredacted);
    let log = file(&r, "game/kiln/logs/kiln.log").unwrap();
    for private in [HOME, "frost-desk", "192.168.1.20", "76561198012345678"] {
        assert!(!log.contains(private) && !r.summary.contains(private), "{private}: {log}");
    }
    assert!(r.summary.contains("are replaced") && r.summary.contains("Replaced in every file") && !r.summary.contains(UNREDACTED_NOTE));
    assert!(zip_bytes(&r).is_ok() && !public_json(&r).is_empty() && shareable(&r).is_ok());
}

/// (0.2.0-dev.32.36) launcher.log's MCP lines are written as they are (a change tool's arguments as the agent sent them,
/// only credentials blanked): the support report redacts them when it bundles launcher.log, the folders, names, Steam
/// ids and addresses as in every file and the address, host, URL and account fields as in a JSON file.
#[test]
fn the_mcp_lines_of_launcher_log_are_redacted_in_the_report() {
    let f = Fx::healthy("mcp-audit");
    let launcher_log = f.root.join("data/logs/launcher.log");
    std::fs::create_dir_all(launcher_log.parent().unwrap()).unwrap();
    let args = serde_json::json!({
        "path": format!("{HOME}/Downloads/pack.kilnpack"), "steamId": "76561198012345678", "note": "from 192.168.1.20 on frost-desk",
        "url": "https://example.org/private/pack.zip", "host": "lab.example.net", "address": "lab.example.net:15636",
        "accountName": "frostacct", "port": 15636, "token": "<secret>", "name": "Isles",
    });
    let win = serde_json::json!({"dir": r"C:\users\frostling\Saved Games\Enshrouded", "pageUrl": "https://example.org/u/frostacct"});
    std::fs::write(&launcher_log, format!(
        "2026-12-10T12:00:00Z mcp: tool package_install {args}: done\n\
         2026-12-10T12:00:01Z mcp: tool saves_restore {win}: refused or failed: [not_found] no backup in {HOME}/x\n\
         2026-12-10T12:00:02Z mcp: saves_delete: the player was asked \"Delete the backup in {HOME}/b?\": yes\n")).unwrap();
    let r = build(&f.input());
    let log = file(&r, "launcher/launcher.log").unwrap();
    for private in [HOME, "frostling", "76561198012345678", "192.168.1.20", "frost-desk", "example.org", "lab.example.net", "frostacct"] {
        assert!(!log.to_lowercase().contains(private), "{private}: {log}");
    }
    // the lines stay readable: the tool, the fields that name nothing private, the outcome
    for kept in ["mcp: tool package_install {", "\"url\":\"<redacted>\"", "\"host\":\"<redacted>\"", "\"accountName\":\"<redacted>\"",
        "\"name\":\"Isles\"", "\"port\":15636", "\"pageUrl\":\"<redacted>\"", "\"steamId\":\"<redacted>\"", "<home>/Downloads/pack.kilnpack", "from <ip> on <host>", ": done",
        "refused or failed: [not_found]", "the player was asked \"Delete the backup in <home>/b?\": yes"] {
        assert!(log.contains(kept), "{kept}: {log}");
    }
}

#[test]
fn json_fields_in_log_lines() {
    assert_eq!(redact_json_fields(r#"a {"url":"https://x/\"q\"", "n": 1, "ip": -1.5e3, "o": {"host": "h"}, "key":null} "url" b"#),
        r#"a {"url":"<redacted>", "n": 1, "ip": "<redacted>", "o": {"host": "<redacted>"}, "key":null} "url" b"#);
    // a quote that never closes on its line, or a quoted text that is no field, stays as it is
    assert_eq!(redact_json_fields("asked \"Remove the url\": yes\n\"host: x\n"), "asked \"Remove the url\": yes\n\"host: x\n");
    assert_eq!(redact_json_fields("ü \"address\": \"ß\" é"), "ü \"address\": \"<redacted>\" é");
}

#[test]
fn overlay_guard_collection_is_bounded_redacted_and_listed_as_kiln_state() {
    let f = Fx::healthy("overlay-guard-collection");
    let private = "password=hunter2 /var/home/frostling/overlay frost-desk 192.168.1.20\n";
    let mut text = private.to_string();
    text.push_str(&"x".repeat(FILE_MAX as usize - text.len()));
    text.push_str("NOT_COLLECTED_AFTER_THE_CAP");
    f.w(OVERLAY_GUARD, &text);
    let mut input = f.input();
    input.exclude = vec!["game/kiln/state/overlay-start.guard".into(), EXCLUDE_OTHER_MODS.into()];
    let r = build(&input);
    let raw = file(&r, "game/kiln/state/overlay-start.guard").expect("Kiln's own state cannot be left out");
    assert!(raw.starts_with("... (only the first 1.0 MB of this file)\n"), "{}", &raw[..raw.len().min(100)]);
    assert!(raw.contains("<redacted>") && raw.contains("<home>") && raw.contains("<host>") && raw.contains("<ip>"));
    for secret in ["hunter2", "frostling", "frost-desk", "192.168.1.20", "NOT_COLLECTED_AFTER_THE_CAP"] {
        assert!(!raw.contains(secret), "{secret} must not be collected");
    }
    let c = contents(&r);
    let entry = c.files.iter().find(|entry| entry.path == "game/kiln/state/overlay-start.guard").unwrap();
    assert_eq!((entry.group, entry.about.as_str(), entry.excludable, entry.excluded), (FileGroup::Settings, "state", false, false));
    assert!(r.summary.contains("Overlay guard: a record this launcher does not read"));
}

#[cfg(unix)]
#[test]
fn overlay_guard_file_links_are_not_followed() {
    let f = Fx::healthy("overlay-guard-link");
    let outside = f.root.join("outside.guard");
    std::fs::write(&outside, "5 1 3 3 1 0 - w2-none\nDO_NOT_COLLECT_FROM_LINK\n").unwrap();
    std::os::unix::fs::symlink(&outside, f.game.join(OVERLAY_GUARD)).unwrap();
    let r = build(&f.input());
    assert!(!r.summary.contains("Overlay guard:"));
    assert!(file(&r, "game/kiln/state/overlay-start.guard").is_none());
    assert!(r.files.iter().all(|(_, bytes)| !String::from_utf8_lossy(bytes).contains("DO_NOT_COLLECT_FROM_LINK")));
}

/// Player report (Nexus, 2026-11-11): a client's server mods (Loot Leveler) are "skipped" in the menu's mods.json and
/// start with the player's own world. The report says so in words, and does not count them as failed.
#[test]
fn server_mods_waiting_for_the_players_world_are_a_note() {
    let f = Fx::healthy("hosted");
    f.w("kiln/state/mods.json", format!(r#"{{"format":1,"pid":412,"written":"2026-11-10T11:00:01Z","generation":3,"mods":[
        {{"id":"loot-leveler","version":"0.1.0","state":"skipped","reason":"{}"}},
        {{"id":"enemy-leveler","version":"0.1.0","state":"skipped","reason":"{}"}}]}}"#,
        crate::profile::GAME_HOSTED_WAITING, crate::profile::GAME_HOSTED_OFF).as_bytes());
    let r = build(&f.input());
    assert!(!ids(&r).contains(&"mod-failed"));
    let wait = finding(&r, "hosted-mods");
    assert_eq!(wait.level, Level::Info);
    assert_eq!(wait.text, "loot-leveler starts with the player's own world (single-player or co-op), so \"skipped\" in the main menu is \
        expected; it does not run in someone else's world.");
    let off = finding(&r, "hosted-off");
    assert_eq!(off.level, Level::Warning);
    assert!(off.text.contains("enemy-leveler") && off.text.contains("\"hosted\": false"), "{}", off.text);
    assert!(r.summary.contains("loot-leveler") && r.summary.contains("[note] loot-leveler starts with"), "{}", r.summary);
}

// ---------------------------------------------------------------- broken installs, bounds

#[test]
fn broken_profile_and_unreadable_files_still_give_a_report() {
    let f = Fx::healthy("broken");
    f.w("kiln/profile.json", b"{ not json");
    let r = build(&f.input());
    assert!(finding(&r, "profile-invalid").text.contains("not readable"));
    assert!(r.errors.iter().any(|e| e.contains("kiln/profile.json")), "{:?}", r.errors);
    assert!(file(&r, "game/kiln/logs/kiln.log").is_some(), "the rest is still there");
    assert!(file(&r, "game/kiln/profile.json").is_some_and(|t| t.contains("not json")), "the broken file itself is in it");
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let p = f.game.join("kiln/state/mods.json");
        std::fs::set_permissions(&p, std::fs::Permissions::from_mode(0o000)).unwrap();
        if std::fs::read(&p).is_err() {
            // (as root every file is readable)
            let r = build(&f.input());
            assert!(r.errors.iter().any(|e| e.contains("mods.json")), "{:?}", r.errors);
            assert!(file(&r, "summary.txt").unwrap().contains("Not readable"));
        }
        std::fs::set_permissions(&p, std::fs::Permissions::from_mode(0o644)).unwrap();
    }
}

#[test]
fn no_game_folder_or_a_missing_one() {
    let f = Fx::new("nogame");
    let mut i = f.input();
    i.install = None;
    let r = build(&i);
    assert_eq!(r.findings[0].id, "no-game");
    assert!(file(&r, "summary.txt").is_some());
    i.game_dir = Some(f.root.join("not-there"));
    let r = build(&i);
    assert!(r.errors.iter().any(|e| e.contains("does not exist")), "{:?}", r.errors);
    assert!(r.summary.contains("Left out"));
}

/// (dev.29.18) A finding the launcher knows (WebKit's sandbox) is listed with the report's own, problems first, in
/// summary.txt, report.json and the short summary, redacted like them; with a game and without one.
#[test]
fn the_callers_findings_are_listed_with_the_reports_own() {
    let f = Fx::new("caller-findings");
    let mut i = f.input();
    i.findings.push(Finding { id: "webkit-sandbox".into(), level: Level::Problem,
        text: format!("WebKit's sandbox cannot start on this system (bwrap: setting up uid map: Permission denied); launcher.log: {HOME}/.local/share/kiln/logs/launcher.log") });
    for game in [true, false] {
        if !game {
            i.install = None;
        }
        let r = build(&i);
        let w = r.findings.iter().find(|x| x.id == "webkit-sandbox").expect("listed");
        assert_eq!(w.level, Level::Problem);
        assert!(w.text.contains("<home>/.local/share/kiln/logs/launcher.log") && !w.text.contains(HOME), "{}", w.text);
        assert_eq!(r.findings[0].level, Level::Problem, "problems first");
        assert!(r.summary.contains("[problem] WebKit's sandbox cannot start"), "{}", r.summary);
        assert!(r.short.contains("WebKit's sandbox cannot start"), "{}", r.short);
        assert!(file(&r, "report.json").unwrap().contains("\"webkit-sandbox\""));
    }
    // none given: none listed
    assert!(build(&f.input()).findings.iter().all(|x| x.id != "webkit-sandbox"));
}

#[test]
fn size_bounds() {
    let f = Fx::healthy("big");
    let line = "[I 11:00:00.000] [host] stats: chat-plus: pre 0.0001 ms/step, post 0.0000 ms/step, max 0.001 ms, 0.002 ms/s, faults 0\n";
    f.w("kiln/logs/kiln.log", line.repeat((8 << 20) / line.len()));
    f.w("kiln/state/hooks.json", format!("{{\"x\":\"{}\"}}", "a".repeat(3 << 20)));
    for i in 0..3000 {
        f.w(&format!("kiln/mods/m{i:04}/kiln.mod.json"), b"{}");
    }
    let r = build(&f.input());
    let log = file(&r, "game/kiln/logs/kiln.log").unwrap();
    assert!(log.len() as u64 <= KILN_LOG_MAX + 200 && log.starts_with("... (older lines left out"), "{}", log.len());
    assert!(file(&r, "game/kiln/state/hooks.json").unwrap().len() as u64 <= FILE_MAX + 200);
    assert!(file(&r, "listings/mod-folders.txt").unwrap().contains("cut at"));
    let total: usize = r.files.iter().map(|(_, b)| b.len()).sum();
    assert!(total <= TOTAL_MAX + r.summary.len() + 64 * 1024, "{total}");
}

// ---------------------------------------------------------------- privacy over a whole tree

#[test]
fn nothing_private_in_any_file() {
    let f = Fx::healthy("leak");
    let root = f.root.to_string_lossy().into_owned();
    let private = format!(
        "[I 1] [kiln] paths: Z:\\var\\home\\frostling\\Enshrouded, /var/home/frostling/.steam, C:\\users\\frostling\\AppData, {root}/x\n\
         [I 2] [net] joined 203.0.113.7:15636 as 76561198000000001 on frost-desk, userdata/12345678\n\
         [I 3] [kiln] FROSTLING logged in\n");
    f.w("kiln/logs/kiln.log", format!("[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\n{private}"));
    f.w("kiln/logs/proxy.log", &private);
    f.w("kiln/logs/eml.log", &private);
    f.w("shroudlink_client.log", &private);
    f.w("kiln/state/last-server.json", br#"{"format":1,"written":"2026-11-10T11:00:00Z","outcome":"welcome","server":{"id":"srv-1","name":"Isles","address":"203.0.113.7:15636"},"modpack":{"url":"https://example.org/p.zip?key=hunter3","sha256":"00"},"required":[]}"#);
    f.w("kiln/kiln.json", br#"{"policy":"verified-only","admin":{"token":"s3cr3t-token"},"remote":{"password":"hunter2"}}"#);
    f.w("kiln/config/network.json", br#"{"password":"hunter2-network"}"#);
    f.w("kiln/data/kiln-admin/admin-token", b"admintokenvalue");
    f.w("kiln/data/worlds/w1/save.bin", b"SAVEBYTES");
    f.w("kiln/mods/chat-plus/main.lua", b"MODCONTENTSECRET");
    f.w("kiln/mods/frostling-tweaks/kiln.mod.json", br#"{"id":"frostling-tweaks","version":"1.0.0"}"#);
    let launcher_log = f.root.join("data/logs/launcher.log");
    std::fs::create_dir_all(launcher_log.parent().unwrap()).unwrap();
    std::fs::write(&launcher_log, &private).unwrap();
    let r = build(&f.input());
    assert!(file(&r, "launcher/launcher.log").is_some());
    assert!(file(&r, "game/kiln/kiln.json").is_some_and(|t| t.contains("verified-only")));
    for (name, bytes) in &r.files {
        let t = String::from_utf8_lossy(bytes).to_lowercase();
        for bad in ["frostling", "frost-desk", "76561198000000001", "203.0.113.7", "12345678", "s3cr3t-token", "hunter2", "hunter3",
            "admintokenvalue", "savebytes", "modcontentsecret", &root.to_lowercase()] {
            assert!(!t.contains(bad), "{name} holds {bad:?}:\n{}", String::from_utf8_lossy(bytes));
        }
    }
    for t in [&r.short, &r.summary] {
        assert!(!t.to_lowercase().contains("frostling"));
    }
    for f in &r.findings {
        assert!(!f.text.to_lowercase().contains("frostling"), "{}", f.text);
    }
    assert!(r.summary.contains("<home>"), "the folder is shown redacted");
    assert!(!r.files.iter().any(|(n, _)| n.contains("kiln/config") || n.contains("kiln/data") || n.contains("main.lua")));
}

#[cfg(feature = "zip")]
#[test]
fn writes_a_zip() {
    let f = Fx::healthy("zip");
    let r = build(&f.input());
    let out = f.root.join(file_name(SystemTime::now()));
    let size = write_zip(&r, &out).unwrap();
    assert!(size > 0 && size < 1 << 20);
    let mut a = zip::ZipArchive::new(std::fs::File::open(&out).unwrap()).unwrap();
    let names: Vec<String> = (0..a.len()).map(|i| a.by_index(i).unwrap().name().unwrap().to_string()).collect();
    assert_eq!(names[0], "summary.txt");
    assert!(names.contains(&"game/kiln/state/boot.json".to_string()), "{names:?}");
    assert!(out.file_name().unwrap().to_string_lossy().starts_with("kiln-report-20"));
}

/// Two saves of one report file at once (a second click, a second window): both end with the whole zip at the path
/// chosen and no temp file left. With one shared `<file>.tmp` the second one's rename found nothing (2026-11-20).
#[cfg(feature = "zip")]
#[test]
fn saves_of_one_report_file_at_once_all_succeed() {
    let f = Fx::healthy("zip-race");
    let r = build(&f.input());
    let dir = f.root.join("saved");
    std::fs::create_dir_all(&dir).unwrap();
    let out = dir.join("kiln-report.zip");
    let errors: Vec<String> = std::thread::scope(|s| {
        let ws: Vec<_> = (0..4).map(|_| s.spawn(|| (0..10).filter_map(|_| write_zip(&r, &out).err().map(|e| e.message)).collect::<Vec<_>>())).collect();
        ws.into_iter().flat_map(|w| w.join().unwrap()).collect()
    });
    assert!(errors.is_empty(), "{} of 40 saves failed, first: {:?}", errors.len(), errors.first());
    assert!(zip::ZipArchive::new(std::fs::File::open(&out).unwrap()).unwrap().len() > 1);
    let names: Vec<_> = std::fs::read_dir(&dir).unwrap().flatten().map(|e| e.file_name()).collect();
    assert_eq!(names, ["kiln-report.zip"], "nothing else beside it");
}

// ---------------------------------------------------------------- ShroudForge's own startup pass

/// A game folder where ShroudForge's own loader 1.7.9 runs next to Kiln (kiln-shroudforge stood aside) and one
/// made-up startup mod is switched on.
fn sf_own_loader(name: &str) -> Fx {
    let f = Fx::healthy(name);
    f.w("dbghelp.dll", crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH shroudforge/config/modloader-config.json"));
    f.w("shroudforge/shroudforge-runtime.dll", b"runtime");
    f.w("shroudforge/version.json", br#"{"version":"1.7.9"}"#);
    // Kiln's own ShroudForge, which would run the mods if ShroudForge's own loader did not start itself
    f.w("kiln/plugins/kiln-shroudforge.dll", b"adapter");
    f.w("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"runtime");
    f.w("kiln/plugins/shroudforge/version.json", br#"{"version":"1.7.9","build":"kiln.63b8862","host":"kiln"}"#);
    f.w("kiln/state/shroudforge.json", br#"{"format":1,"mode":"self-hosted","pid":412,"side":"client","source":"installed","updated":1794308400,
        "reason":"ShroudForge's own bootstrap runs (Z:\\var\\home\\frostling\\Enshrouded\\winmm.dll)"}"#);
    f.w("mods/bone-caller/mod.json", br#"{"id":"bone-caller","name":"Bone Caller","version":"1.0.0","capabilities":["patch","runtime"]}"#);
    f.w("mods/bone-caller/extended.mod.json", br#"{"schemaVersion":1,"enabled":true,"targets":["client"],"settings":{}}"#);
    f.w("mods/bone-caller/src/mod.lua", "return {}");
    f.w("mods/sky-lamp/mod.json", br#"{"id":"sky-lamp","name":"Sky Lamp","version":"1.0.0","capabilities":["runtime"]}"#);
    f.w("mods/sky-lamp/extended.mod.json", br#"{"schemaVersion":1,"enabled":true,"targets":["client"],"settings":{}}"#);
    f.w("mods/sky-lamp/src/mod.lua", "return {}");
    f
}

/// Player report 327 (13 Nov 2026, a client under Proton): ShroudForge's own loader 1.7.9 ran next to Kiln, could not
/// write its startup mods into the game data ("pregame phase failed: ... (os error 5)", its fault under Wine and
/// Proton) and started the game without them. The launcher showed the mod as on and the report had no word of it: the
/// player had to find ShroudForge's own log. ShroudForge's record of the pass (`shroudforge/state.json` "assets") is
/// now a finding that names the mods and what to change.
#[test]
fn shroudforges_own_failed_startup_pass_is_a_finding() {
    let f = sf_own_loader("sf-pass");
    let mut i = f.input();
    i.install = Some(f.install(Platform::Proton));
    // an applied pass is nothing to find
    f.w("shroudforge/state.json", br#"{"schemaVersion":1,"assets":{"schemaVersion":1,"status":"applied","phase":"startup","target":"enshrouded",
        "completedAt":1794308414,"fingerprint":"f","mods":[{"id":"bone-caller","version":"1.0.0"}]}}"#);
    assert!(!ids(&build(&i)).contains(&"sf-startup-failed"));
    // ShroudForge quotes the system's message, in the system's language
    f.w("shroudforge/state.json", r#"{"schemaVersion":1,"assets":{"schemaVersion":1,"status":"failed","phase":"startup","target":"enshrouded",
        "completedAt":1794308414,"error":"pregame phase failed: Accès refusé. (os error 5)"}}"#);
    let r = build(&i);
    let s = finding(&r, "sf-startup-failed");
    assert_eq!(s.level, Level::Problem);
    assert!(s.text.starts_with("ShroudForge 1.7.9's own loader could not write"), "{}", s.text);
    assert!(s.text.contains("pregame phase failed: Accès refusé. (os error 5)"), "ShroudForge's own words: {}", s.text);
    assert!(s.text.contains("2026-11-10T11:00:14Z"), "when: {}", s.text);
    assert!(s.text.contains("(bone-caller)") && !s.text.contains("sky-lamp"), "only the mods that need the pass: {}", s.text);
    assert!(s.text.contains("WINEDLLOVERRIDES") && s.text.contains("dbghelp") && s.text.contains("dinput8=n,b"), "the cure: {}", s.text);
    assert!(r.summary.contains("ShroudForge's record") && r.summary.contains("failed"), "{}", r.summary);
    // on Windows the same record is said without the Wine cure
    let w = build(&f.input());
    let s = finding(&w, "sf-startup-failed");
    assert!(s.text.contains("(os error 5)") && !s.text.contains("WINEDLLOVERRIDES"), "{}", s.text);
}

/// Review of 6e231b37, finding 1. ShroudForge's words name files, so they can name the home folder. They were put on
/// one line (runs of spaces collapsed) and cut to their bound before the report redacted them: a home folder whose
/// name has two spaces no longer matched, and a cut inside a name left its beginning. The whole original text is
/// redacted first.
#[test]
fn shroudforges_words_are_redacted_before_they_are_put_on_one_line_and_cut() {
    let f = sf_own_loader("sf-redact");
    let record = |error: &str| f.w("shroudforge/state.json", serde_json::json!({"schemaVersion": 1, "assets": {
        "status": "failed", "phase": "startup", "target": "enshrouded", "completedAt": 1794308414u64, "error": error}}).to_string());
    // a home folder with two spaces in its name, as ShroudForge's error would spell it
    let mut i = f.input();
    let mut r = Redactor::new(Some(r"C:\Users\Frost  Ling"), Some("Frost  Ling"), Some("frost-desk"));
    r.add_home(&f.root.to_string_lossy());
    i.redactor = Some(r);
    record(r"pregame phase failed: C:\Users\Frost  Ling\Games\Enshrouded\enshrouded.kfc_resources: Access denied. (os error 5)");
    let rep = build(&i);
    let s = finding(&rep, "sf-startup-failed");
    assert!(s.text.contains(r"pregame phase failed: <home>\Games\Enshrouded\enshrouded.kfc_resources: Access denied. (os error 5)"), "{}", s.text);
    for text in [&s.text, &rep.summary, &rep.short] {
        assert!(!text.contains("Frost") && !text.contains("Ling"), "the name is in the report: {text}");
    }
    // a long text whose bound falls inside the user's name: no beginning of the name is left
    let long = format!("pregame phase failed: {} /var/home/frostling/Games/Enshrouded/enshrouded.kfc: denied", "x".repeat(263));
    assert_eq!(&long[..300][286..], "/var/home/fros", "the fixture: the cut is inside the name");
    record(&long);
    let rep = build(&f.input());
    let s = finding(&rep, "sf-startup-failed");
    for text in [&s.text, &rep.summary, &rep.short] {
        assert!(!text.contains("fros"), "a part of the name is in the report: {text}");
    }
    assert!(s.text.contains(" <home>/Games"), "redacted, then cut: {}", s.text);
}

/// KR-GDZD, KR-9ADC (0.2.0-dev.33.15): a standalone ShroudForge's runtime library left in `<game>/shroudforge/` without
/// its Updater (Kiln Doctor had set the old loader aside) kept every startup pass failing after a game update, and no
/// report showed that folder, so support had to guess. Its top level is now a listing of its own (type, size, modified,
/// name: never a file's contents, never a level below) and a few lines of summary.txt, redacted as every file.
#[test]
fn the_shroudforge_folder_is_listed_top_level_only_without_contents() {
    let f = Fx::healthy("sf-folder");
    f.w("shroudforge/shroudforge-runtime.dll", b"MZ runtime");
    f.w("shroudforge/shroudforge-updater.exe", b"MZ updater");
    f.w("shroudforge/version.json", br#"{"version":"1.7.9","token":"s3cr3t-in-a-file"}"#);
    f.w("shroudforge/config/modloader-config.json", br#"{"apiKey":"never-listed"}"#);
    f.w("shroudforge/backups/outdated-working-baseline/enshrouded/1-2/enshrouded.kfc.bak", b"old");
    f.w("shroudforge/frostling notes.txt", b"a name the player gave");
    let r = build(&f.input());
    let list = file(&r, SF_FOLDER_LISTING).expect("the listing of shroudforge/");
    assert!(list.starts_with("shroudforge/, its top level only: type, size, modified, name. No file contents.\n"), "{list}");
    for name in ["shroudforge/shroudforge-runtime.dll", "shroudforge/shroudforge-updater.exe", "shroudforge/version.json", "shroudforge/config/",
        "shroudforge/backups/", "shroudforge/<user> notes.txt"] {
        assert!(list.lines().any(|l| l.ends_with(name)), "{name}: {list}");
    }
    // kind and size ("MZ runtime": 10 bytes), a folder as a folder
    assert!(list.lines().any(|l| l.starts_with("f  ") && l.contains("  10  ") && l.ends_with("shroudforge/shroudforge-runtime.dll")), "{list}");
    assert!(list.lines().any(|l| l.starts_with("d  ") && l.ends_with("shroudforge/backups/")), "{list}");
    let root = f.root.to_string_lossy();
    for never in ["s3cr3t", "never-listed", "modloader-config.json", "outdated-working-baseline", "enshrouded.kfc.bak", "frostling", root.as_ref()] {
        assert!(!list.contains(never), "{never}: {list}");
    }
    // summary.txt shows the same lines, redacted
    assert!(r.summary.contains("ShroudForge's folder, its top level (type, size, modified, name; no contents):"), "{}", r.summary);
    assert!(r.summary.lines().any(|l| l.trim_start().starts_with("f  ") && l.ends_with("shroudforge/shroudforge-updater.exe")), "{}", r.summary);
    assert!(!r.summary.contains("frostling") && !r.summary.contains("s3cr3t"), "{}", r.summary);
    // a listing (not one the player leaves out), with the other listings before the game's log
    assert_eq!(file_kind(SF_FOLDER_LISTING), (FileGroup::Listings, "listing"));
    assert!(!excludable(SF_FOLDER_LISTING));
    assert!(at(&r, SF_FOLDER_LISTING) < at(&r, "game/enshrouded.log"));

    // no such folder: no listing, and summary.txt says so
    let none = Fx::healthy("sf-folder-none");
    let r = build(&none.input());
    assert!(file(&r, SF_FOLDER_LISTING).is_none());
    assert!(r.summary.contains("ShroudForge's folder: none (no shroudforge/ in the game folder)"), "{}", r.summary);

    // an empty folder says so; under Proton the folder is found in another case, as Windows finds it
    let empty = Fx::healthy("sf-folder-empty");
    std::fs::create_dir_all(empty.game.join("ShroudForge")).unwrap();
    let r = build(&empty.input());
    let list = file(&r, SF_FOLDER_LISTING).unwrap();
    assert!(list.lines().nth(1).is_some_and(|l| l.starts_with("d  ") && l.ends_with("ShroudForge/ (empty)")), "{list}");

    // bounded: at most SF_FOLDER_LIST_MAX lines in the listing, SF_FOLDER_SUMMARY_MAX of them in summary.txt
    let many = Fx::healthy("sf-folder-many");
    for i in 0..SF_FOLDER_LIST_MAX + 50 {
        many.w(&format!("shroudforge/leftover-{i:04}.dll"), b"x");
    }
    let r = build(&many.input());
    let list = file(&r, SF_FOLDER_LISTING).unwrap();
    assert_eq!(list.lines().count(), 1 + SF_FOLDER_LIST_MAX + 1, "the note, the lines, the cut");
    assert!(list.ends_with(&format!("... (cut at {SF_FOLDER_LIST_MAX} lines)\n")), "{}", &list[list.len().saturating_sub(200)..]);
    assert_eq!(r.summary.lines().filter(|l| l.contains("shroudforge/leftover-")).count(), SF_FOLDER_SUMMARY_MAX);
    assert!(r.summary.contains(&format!("  ... and {} more lines ({SF_FOLDER_LISTING})", SF_FOLDER_LIST_MAX + 1 - SF_FOLDER_SUMMARY_MAX)),
        "{}", r.summary);
}

/// The same, safe with links: a link in the folder's place is one line and is not followed, and a link inside it is
/// listed as a link, never followed.
#[cfg(unix)]
#[test]
fn a_linked_shroudforge_folder_is_not_followed() {
    let f = Fx::healthy("sf-folder-link");
    let elsewhere = f.root.join("elsewhere");
    std::fs::create_dir_all(&elsewhere).unwrap();
    std::fs::write(elsewhere.join("private-name.txt"), b"x").unwrap();
    std::os::unix::fs::symlink(&elsewhere, f.game.join("shroudforge")).unwrap();
    let r = build(&f.input());
    let list = file(&r, SF_FOLDER_LISTING).unwrap();
    assert!(list.lines().nth(1).is_some_and(|l| l.starts_with("l  ") && l.ends_with("shroudforge (a link, not followed)")), "{list}");
    assert!(!list.contains("private-name") && !r.summary.contains("private-name"), "{list}");

    let g = Fx::healthy("sf-folder-inner-link");
    let elsewhere = g.root.join("elsewhere");
    std::fs::create_dir_all(&elsewhere).unwrap();
    std::fs::write(elsewhere.join("private-name.txt"), b"x").unwrap();
    g.w("shroudforge/version.json", b"{}");
    std::os::unix::fs::symlink(&elsewhere, g.game.join("shroudforge/inner")).unwrap();
    let r = build(&g.input());
    let list = file(&r, SF_FOLDER_LISTING).unwrap();
    assert!(list.lines().any(|l| l.starts_with("l  ") && l.ends_with("shroudforge/inner")), "{list}");
    assert!(!list.contains("private-name"), "{list}");
}

/// Review of 6e231b37, finding 2: a hosted pass failed, then the player started once without mods. That start skips
/// Kiln's plugins, so the adapter's status and ShroudForge's record are still the earlier start's; the report is about
/// the last start and says nothing of it.
#[test]
fn a_start_without_shroudforge_does_not_repeat_an_earlier_starts_failed_pass() {
    let f = Fx::healthy("sf-old-boot");
    f.w("kiln/plugins/kiln-shroudforge.dll", b"adapter");
    f.w("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"runtime");
    f.w("mods/bone-caller/mod.json", br#"{"id":"bone-caller","name":"Bone Caller","version":"1.0.0","capabilities":["patch","runtime"]}"#);
    f.w("mods/bone-caller/extended.mod.json", br#"{"schemaVersion":1,"enabled":true,"targets":["client"],"settings":{}}"#);
    f.w("mods/bone-caller/src/mod.lua", "return {}");
    // the start of 11:00:00 (Fx::boot, pid 412): Kiln hosted ShroudForge and its pass failed
    f.w("kiln/state/shroudforge.json", br#"{"format":1,"mode":"hosted","source":"bundled","pid":412,"side":"client","updated":1794308900,
        "bundled":{"version":"1.7.9","build":"kiln.63b8862"},"startupPrepared":true}"#);
    f.w("shroudforge/state.json", br#"{"schemaVersion":1,"assets":{"status":"failed","phase":"startup","target":"enshrouded",
        "completedAt":1794308403,"error":"pregame phase failed: could not create a new enshrouded.kfc working baseline"}}"#);
    let s = build(&f.input());
    assert!(finding(&s, "sf-startup-failed").text.starts_with("ShroudForge 1.7.9, hosted by Kiln, could not write"), "that start's failure");
    // the next start, an hour later: play once without mods (the same pid, as under Proton; another, as on Windows)
    for pid in [412, 977] {
        f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
            "format": 1, "kiln": "0.2.0-dev.22", "pid": pid, "started": "2026-11-10T12:00:00Z", "written": "2026-11-10T12:00:02Z", "side": "client",
            "exe": {"name": "enshrouded.exe", "verified": true}, "policy": "verified-only", "hooks": true, "safeIdle": null,
            "playOnce": {"mode": "no-mods", "consumed": true, "nonce": null}, "profile": {"mode": "no-mods"},
            "paths": {"game": r"Z:\var\home\frostling\Enshrouded"}, "chain": [], "plugins": [], "errors": [],
        })).unwrap());
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "sf-startup-failed"), "pid {pid}: {:#?}", r.findings);
        assert!(!r.summary.contains("ShroudForge's record of its startup pass"), "pid {pid}: {}", r.summary);
    }
}

/// dev.29.18 (inbox 79): Kiln's ShroudForge ran its startup pass again without the one mod it failed in. The report
/// names the mod and its error as a warning; the other mods loaded, so it is no `sf-startup-failed`.
#[test]
fn a_startup_pass_that_ran_without_one_mod_is_a_warning() {
    let f = Fx::healthy("sf-skipped");
    f.w("kiln/plugins/kiln-shroudforge.dll", b"adapter");
    f.w("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"runtime");
    for id in ["bone-caller", "wisp"] {
        f.w(&format!("mods/{id}/mod.json"), serde_json::to_vec(&serde_json::json!({"id": id, "name": id, "version": "1.0.0", "capabilities": ["patch"]})).unwrap());
        f.w(&format!("mods/{id}/extended.mod.json"), br#"{"schemaVersion":1,"enabled":true,"targets":["client"],"settings":{}}"#);
        f.w(&format!("mods/{id}/src/mod.lua"), "return {}");
    }
    f.w("kiln/state/shroudforge.json", br#"{"format":1,"mode":"hosted","source":"bundled","pid":412,"side":"client","updated":1794308430,
        "bundled":{"version":"1.7.9","build":"kiln.4b1ab16"},"startupPrepared":true}"#);
    f.w("shroudforge/state.json", br#"{"schemaVersion":1,"assets":{"schemaVersion":1,"status":"applied","phase":"startup","target":"enshrouded",
        "completedAt":1794308405,"fingerprint":"f","mods":[{"id":"bone-caller","version":"1.0.0"}],
        "skipped":[{"id":"wisp","name":"Wisp Light Timer","version":"1.0.3","error":"runtime error: Missing base localization: keenglish"}]}}"#);
    let r = build(&f.input());
    let s = finding(&r, "sf-startup-skipped");
    assert_eq!(s.level, Level::Warning);
    assert!(s.text.starts_with("ShroudForge 1.7.9, hosted by Kiln, left Wisp Light Timer (wisp 1.0.3) out of its startup pass"), "{}", s.text);
    assert!(s.text.contains("(runtime error: Missing base localization: keenglish)") && s.text.contains("The other mod that needs that step loaded")
        && s.text.ends_with("Turn Wisp Light Timer off, or check whether it clashes with another mod: one that changes the same game data can make its check fail."),
        "{}", s.text);
    assert!(!r.findings.iter().any(|x| x.id == "sf-startup-failed"), "{:#?}", r.findings);
    assert!(r.summary.contains("ShroudForge's record of its startup pass (state.json \"assets\"): applied at 2026-11-10T11:00:05Z without Wisp Light Timer"),
        "{}", r.summary);
}

#[test]
fn print_fixture_summary() {
    // `cargo test -p kiln-manage report::tests::print_fixture_summary -- --nocapture` shows a fixture's summary.txt
    let f = Fx::healthy("print");
    f.rm("kiln/kiln-core.dll");
    f.w("kiln/mods/extra-mod/kiln.mod.json", br#"{"id":"extra-mod","version":"1.0.0","apiVersion":"0.2"}"#);
    f.w("kiln/state/eml.json", br#"{"pid":1,"phase":"aside","reason":"dbghelp.dll is loaded: EML's own loader patched the game files this start","mods":[]}"#);
    f.w("dbghelp.dll", crate::pe::build_test_dll(&[], b"EML_LOG_FILE_PATH"));
    f.w("kiln/chain.ini", "[chain]\nchain/emf-dinput8.dll\n");
    let r = build(&f.input());
    println!("{}\n---- short ----\n{}", r.summary, r.short);
}

#[test]
fn redacting_twice_changes_nothing() {
    let mut r = Redactor::new(Some(HOME), Some("frostling"), Some("frost-desk"));
    r.add_whole_word("Steam", "<steam-name>");
    r.add_whole_word("Ember Knight", "<steam-name>");
    let once = redact("Z:\\var\\home\\frostling\\x frost-desk 76561198000000001 10.1.2.3 Ember Knight steam", &r);
    assert_eq!(once, "<home>\\x <host> <steamid> <ip> <steam-name> steam");
    assert_eq!(redact(&once, &r), once);
}

#[test]
fn a_default_account_name_is_not_a_secret() {
    // every Steam Deck's user is `deck`: the home folder goes, the word stays readable
    let r = Redactor::new(Some("/home/deck"), Some("deck"), None);
    let text = "Steam Deck: yes\nZ:\\home\\deck\\.local\\share\\kiln\\library\n/home/deck/.steam steamdeck";
    assert_eq!(redact(text, &r), "Steam Deck: yes\n<home>\\.local\\share\\kiln\\library\n<home>/.steam steamdeck");
}

#[test]
fn chained_loader_override_finding() {
    let f = Fx::healthy("chained-override");
    let mut input = f.input();
    input.install = Some(f.install(Platform::Proton));
    let r = build(&input);
    assert!(!ids(&r).contains(&"proton-chained-override"));
    assert!(finding(&r, "proton-override").text.contains(crate::game::DLL_OVERRIDE_ADVICE));
    f.w("kiln/chain.ini", "[chain]\n..\\xinput9_1_0.dll\n");
    f.w("xinput9_1_0.dll", "fixture");
    let r = build(&input);
    assert!(r.summary.contains("dinput8 override: no; chained xinput9_1_0 override missing: yes"));
    let n = finding(&r, "proton-chained-override");
    assert_eq!(n.level, Level::Warning);
    assert!(n.text.contains("Ultimate ASI Loader") && n.text.contains(".asi plugins"));
    assert!(!n.text.contains("Kiln may not load"));
    assert!(finding(&r, "proton-override").text.contains("dinput8,xinput9_1_0=n,b"));
    let prefix = f.root.join("pfx");
    std::fs::create_dir_all(&prefix).unwrap();
    std::fs::write(prefix.join("user.reg"), "[Software\\\\Wine\\\\DllOverrides]\n\"dinput8\"=\"native,builtin\"\n").unwrap();
    input.install.as_mut().unwrap().prefix = Some(prefix.clone());
    let r = build(&input);
    assert!(!ids(&r).contains(&"proton-override"));
    assert!(ids(&r).contains(&"proton-chained-override"));
    std::fs::write(prefix.join("user.reg"), "[Software\\\\Wine\\\\DllOverrides]\n\"dinput8\"=\"native,builtin\"\n\"xinput9_1_0\"=\"native,builtin\"\n").unwrap();
    assert!(!ids(&build(&input)).contains(&"proton-chained-override"));
    input.install.as_mut().unwrap().platform = Platform::Windows;
    assert!(!ids(&build(&input)).contains(&"proton-chained-override"));
}

#[test]
fn shroudlink_addon_finding_is_one_info_and_client_only() {
    let fx = Fx::new("sl-addon-hint");
    fx.w("enshrouded.exe", b"fixture only");
    fx.profile(serde_json::json!(false), serde_json::json!({"shroudlink":[
        {"id":"assistants","path":"sl/assistants"}, {"id":"expeditions","path":"sl/expeditions"}
    ]}));
    let input = fx.input();
    let report = build(&input);
    let findings = report.findings.iter().filter(|f| f.id == "shroudlink-client-addon").collect::<Vec<_>>();
    assert_eq!(findings.len(), 1);
    assert_eq!(findings[0].level, Level::Info);
    assert!(findings[0].text.contains("My mods") && findings[0].text.contains("assistants, expeditions"));
    let mut server = input.clone();
    server.install.as_mut().unwrap().kind = GameKind::Server;
    assert!(!build(&server).findings.iter().any(|f| f.id == "shroudlink-client-addon"));
    fx.profile(serde_json::json!(false), serde_json::json!({"shroudlink":[{"id":"assistants","path":"sl","enabled":false}]}));
    assert!(!build(&input).findings.iter().any(|f| f.id == "shroudlink-client-addon"));
    fx.profile(serde_json::json!(false), serde_json::json!({"shroudlink":[{"id":"assistants","path":"sl"}]}));
    fx.w("kiln/chain/renamed.dll", crate::pe::build_test_dll(&["DirectInput8Create", "shroudlink_shutdown"], b""));
    fx.w("kiln/chain.ini", "[chain]\nchain\\renamed.dll\n");
    assert!(!build(&input).findings.iter().any(|f| f.id == "shroudlink-client-addon"));
}

/// Inbox 38 (sosmic, 16 Nov 2026): an EML mod the launcher had on was listed "off" in the summary's Profile section.
/// The game's profile had it `enabled: false` with an `emlRuntimeBlocked` reason (ShroudForge's runtime was switched
/// off at activation). The section says it is on and why its data was not applied; a mod the player switched off
/// stays "off".
#[test]
fn a_runtime_blocked_eml_mod_reads_on_not_applied() {
    let f = Fx::healthy("eml-blocked");
    let why = "needs ShroudForge's runtime, which the KILN_SHROUDFORGE=0 environment variable switches off";
    f.w("kiln/profile.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "id": "my-mods", "name": "My mods", "generation": 3, "dropins": false,
        "configDir": r"Z:\var\home\frostling\.local\share\kiln\profiles\my-mods\config",
        "emlRuntimeBlocked": {"ammo-slots": why},
        "mods": {"eml": [
            {"id": "ammo-slots", "version": "0.8.2", "path": r"Z:\lib\eml\ammo-slots", "enabled": false},
            {"id": "other-eml", "version": "1.0.0", "path": r"Z:\lib\eml\other-eml", "enabled": false},
        ]},
    })).unwrap());
    let r = build(&f.input());
    let line = r.summary.lines().find(|l| l.contains("ammo-slots") && l.contains("0.8.2")).unwrap_or_default();
    assert!(line.contains(&format!("on, not applied: {why}")), "{}", r.summary);
    let other = r.summary.lines().find(|l| l.contains("other-eml")).unwrap_or_default();
    assert!(other.trim_end().ends_with("off"), "{}", r.summary);
}

/// 0.2.0-dev.33: a Steam Deck on Valve's Proton 11.0-3 (Steam's default, empty launch options) booted Kiln, yet the
/// report warned that the dinput8 override was missing, and its runner line gave the prefix format (11.0-100) as the
/// Proton version. The last start under Proton decides first: it loaded Kiln, so no warning; a later one that did not
/// load it gets the warning, naming that start.
#[test]
fn proton_override_follows_the_last_start_under_proton() {
    let f = Fx::healthy("proton-last-start");
    let mut input = f.input();
    let mut inst = f.install(Platform::Proton);
    let compatdata = f.root.join("steamapps/compatdata/1203620");
    let tool = f.root.join("steamapps/common/Proton 11.0");
    std::fs::create_dir_all(tool.join("files/bin")).unwrap();
    std::fs::write(tool.join("files/bin/wine"), "").unwrap();
    std::fs::write(tool.join("version"), "1700000000 proton-9.0-4\n").unwrap();
    std::fs::create_dir_all(compatdata.join("pfx")).unwrap();
    std::fs::write(compatdata.join("config_info"), format!("11.0-100\n{}/files/share/fonts/\n", tool.display())).unwrap();
    std::fs::write(compatdata.join("version"), "11.0-100\n").unwrap();
    inst.prefix = Some(compatdata.join("pfx"));
    input.install = Some(inst);
    let set = |p: &Path, t: std::time::SystemTime| std::fs::File::options().write(true).open(p).unwrap().set_modified(t).unwrap();
    let base = std::time::SystemTime::now() - std::time::Duration::from_secs(3600);
    let at = |s: u64| base + std::time::Duration::from_secs(s);
    set(&f.game.join("dinput8.dll"), at(0));
    set(&f.game.join("kiln/state/boot.json"), at(0));
    // the last start (the prefix's version file, which Proton rewrites on every start), then Kiln's proxy log of it
    set(&compatdata.join("version"), at(100));
    set(&f.game.join("kiln/logs/proxy.log"), at(101));

    // loaded with no override, on a build that would otherwise get the advice (proton-9.0-4): no warning, a quiet note
    let r = build(&input);
    assert!(!ids(&r).contains(&"proton-override"), "{:#?}", r.findings);
    assert!(r.summary.contains("Compat tool:   Steam's default (last run with proton-9.0-4; prefix format 11.0-100)"), "{}", r.summary);
    assert!(r.summary.contains("dinput8 override: no, not needed: Kiln loaded without it;"), "{}", r.summary);
    assert!(r.summary.contains("the last start under Proton (") && r.summary.contains(") loaded Kiln's dinput8.dll)"), "{}", r.summary);
    assert!(r.short.contains("Proton: proton-9.0-4"), "{}", r.short);

    // Valve's Proton 11 with no start of this Kiln yet (it was put there after a start that did not load the old one):
    // not needed either, by the build
    std::fs::write(tool.join("version"), "1796000000 proton-11.0-3\n").unwrap();
    set(&f.game.join("kiln/logs/proxy.log"), at(0));
    set(&f.game.join("dinput8.dll"), at(200));
    let r = build(&input);
    assert!(!ids(&r).contains(&"proton-override"), "{:#?}", r.findings);
    assert!(r.summary.contains("last run with proton-11.0-3; prefix format 11.0-100") && r.summary.contains("dinput8 override: no, not needed with this Proton;"), "{}", r.summary);

    // a later start that did not load Kiln: the warning, with that start, even on Proton 11
    set(&f.game.join("dinput8.dll"), at(0));
    set(&compatdata.join("version"), at(300));
    let r = build(&input);
    let w = finding(&r, "proton-override");
    assert_eq!(w.level, Level::Warning);
    assert!(w.text.starts_with("The last start under Proton (") && w.text.contains("did not load Kiln's dinput8.dll"), "{}", w.text);
    assert!(w.text.contains(crate::game::DLL_OVERRIDE_ADVICE), "{}", w.text);
    assert!(r.summary.contains("dinput8 override: no;") && r.summary.contains("did not load Kiln's dinput8.dll)"), "{}", r.summary);

    // no start of this prefix at all and a build that needs it: the old warning
    std::fs::write(tool.join("version"), "1700000000 proton-9.0-4\n").unwrap();
    std::fs::remove_file(compatdata.join("version")).unwrap();
    let r = build(&input);
    assert!(finding(&r, "proton-override").text.starts_with("Steam's launch options for Enshrouded have no dinput8 override"));
    assert!(r.summary.contains("(last run with proton-9.0-4; no prefix version file yet)"), "{}", r.summary);
}

/// (dev.29.17) A custom folder that starts directly: the report says so, has no Steam launch-option finding (a direct
/// start sets the override itself), keeps the build check, and carries the Proton/Wine output of the last direct start.
#[test]
fn a_custom_folder_started_directly() {
    let f = Fx::healthy("direct");
    let mut i = f.input();
    let mut inst = f.install(Platform::Proton);
    inst.source = "manual".into();
    i.install = Some(inst.clone());
    let dirs = i.dirs.clone().unwrap();
    std::fs::create_dir_all(dirs.logs()).unwrap();
    std::fs::write(crate::launch::direct_log(&dirs, &inst), "wine: created the configuration directory\n").unwrap();
    let r = build(&i);
    assert!(r.summary.contains("Custom folder: yes"), "{}", r.summary);
    assert!(r.summary.contains("Start:         directly"), "{}", r.summary);
    assert!(!r.summary.contains("Launch opts:"), "{}", r.summary);
    assert!(!ids(&r).contains(&"proton-override"));
    assert!(r.files.iter().any(|(n, _)| n == "launcher/game-start.log"), "{:?}", r.files.iter().map(|(n, _)| n).collect::<Vec<_>>());
    // through Steam after all: the launch options count again
    crate::game::write_record(&dirs, &inst, None).unwrap();
    crate::game::set_start(&dirs, &inst.id, &crate::direct::StartSettings { mode: Some(crate::direct::StartMode::Steam), ..Default::default() }, &[]).unwrap();
    let r = build(&i);
    assert!(r.summary.contains("Start:         through Steam"), "{}", r.summary);
    assert!(finding(&r, "proton-override").text.contains(crate::game::DLL_OVERRIDE_ADVICE));
}


// ---------------------------------------------------------------- what is in a report (dev.29.22)

/// A player declined to send a report: "a little too much personal information". The launcher's "What's in this report"
/// groups the files; only other mods' and tools' files can be left out (support needs Kiln's own logs, the settings and
/// the listings).
#[test]
fn file_kinds_group_the_zip_and_only_other_mods_files_can_be_left_out() {
    for (p, g, about) in [
        ("summary.txt", FileGroup::Kiln, "summary"),
        ("report.json", FileGroup::Kiln, "findings"),
        ("game/kiln/logs/kiln.log", FileGroup::Kiln, "kiln-log"),
        ("game/kiln/logs/kiln.prev.log", FileGroup::Kiln, "kiln-prev-log"),
        ("game/kiln/logs/proxy.log", FileGroup::Kiln, "proxy-log"),
        ("game/kiln/logs/eml.log", FileGroup::Kiln, "eml-log"),
        ("game/kiln/logs/tick-stats.jsonl", FileGroup::Kiln, "tick-stats"),
        ("game/kiln/logs/greeneye-loader.log", FileGroup::Kiln, "greeneye-bridge"),
        ("game/kiln/crash-reports/crash-2026-11-10.txt", FileGroup::Kiln, "crash"),
        ("launcher/launcher.log", FileGroup::Kiln, "launcher-log"),
        ("launcher/game-start.log", FileGroup::Kiln, "game-start"),
        ("game/kiln/state/boot.json", FileGroup::Settings, "state"),
        ("game/kiln/profile.json", FileGroup::Settings, "profile"),
        ("game/kiln/chain.ini", FileGroup::Settings, "chain"),
        ("game/dinput8-chain.ini", FileGroup::Settings, "chain"),
        ("game/kiln/kiln.json", FileGroup::Settings, "kiln-json"),
        ("game/kiln/.install.json", FileGroup::Settings, "receipt"),
        ("listings/game-folder.txt", FileGroup::Listings, "game-folder"),
        ("listings/mod-folders.txt", FileGroup::Listings, "mod-folders"),
        ("game/BuildingTools.log", FileGroup::Mods, "building-tools"),
        ("game/BuildingTools.prev.log", FileGroup::Mods, "building-tools"),
        ("game/shroudlink.log", FileGroup::Mods, "shroudlink"),
        ("game/shroudlink_client.log", FileGroup::Mods, "shroudlink"),
        ("game/auto-loot-plus.log", FileGroup::Mods, "auto-loot"),
        ("game/XHL-Native-Plugin-Host.log", FileGroup::Mods, "xhl-core"),
        ("game/kiln/chain/xhl-core/XHL-Native-Plugin-Host.log", FileGroup::Mods, "xhl-core"),
        ("game/greeneye/loader.log", FileGroup::Mods, "greeneye"),
        ("greeneye-mods/unlock-map/game/unlock_map_markers.log", FileGroup::Mods, "greeneye"),
        ("game/OptiScaler.ini", FileGroup::Mods, "optiscaler-settings"),
        ("game/optiscaler.log", FileGroup::Mods, "optiscaler-log"),
        ("game/SomeNewMod.log", FileGroup::Mods, "mod-log"),
    ] {
        assert_eq!(file_kind(p), (g, about), "{p}");
        assert_eq!(excludable(p), g == FileGroup::Mods, "{p}");
    }
}

#[cfg(feature = "zip")]
#[test]
fn a_left_out_file_is_described_but_not_in_the_zip_and_kilns_own_cannot_be_left_out() {
    let f = Fx::healthy("left-out");
    f.w("BuildingTools.log", "[BT] loaded from Z:\\var\\home\\frostling\\Enshrouded\n");
    f.w("auto-loot-plus.log", "[ALP] patterns found\n");
    let mut input = f.input();
    input.exclude = vec!["game/BuildingTools.log".into(), "game/kiln/logs/kiln.log".into(), "listings/game-folder.txt".into()];
    let r = build(&input);
    assert!(file(&r, "game/BuildingTools.log").is_none(), "left out");
    assert!(file(&r, "game/auto-loot-plus.log").is_some(), "not asked for");
    assert!(file(&r, "game/kiln/logs/kiln.log").is_some() && file(&r, "listings/game-folder.txt").is_some(), "Kiln's own files and the listings stay");
    assert_eq!(r.left_out.iter().map(|(n, _)| n.as_str()).collect::<Vec<_>>(), ["game/BuildingTools.log"]);
    let summary = file(&r, "summary.txt").unwrap();
    assert!(summary.contains("Left out by the player (other mods' own files):\n  game/BuildingTools.log"), "{summary}");
    let json: serde_json::Value = serde_json::from_str(file(&r, "report.json").unwrap()).unwrap();
    assert_eq!(json["leftOut"], serde_json::json!(["game/BuildingTools.log"]));
    // the zip has no trace of it
    let zip = zip_bytes(&r).unwrap();
    let mut z = zip::ZipArchive::new(std::io::Cursor::new(zip)).unwrap();
    let names: Vec<String> = (0..z.len()).map(|i| z.by_index(i).unwrap().name().unwrap().into_owned()).collect();
    assert!(!names.iter().any(|n| n.contains("BuildingTools")), "{names:?}");

    // every other mod's file at once
    input.exclude = vec![EXCLUDE_OTHER_MODS.into()];
    let all = build(&input);
    assert!(all.files.iter().all(|(n, _)| !excludable(n)), "{:?}", all.files.iter().map(|(n, _)| n).collect::<Vec<_>>());
    assert_eq!(all.left_out.len(), 2);

    // nothing asked: as before, nothing left out and no line about it
    let none = build(&f.input());
    assert!(none.left_out.is_empty() && !file(&none, "summary.txt").unwrap().contains("Left out by the player"));
}

/// A server whose user group rights an older Kiln saved under capitalised keys (BeerdedFury, 0.2.0-dev.32.2): a finding
/// support's known-problems list can match, with counts and rights only (no group name, no password).
#[test]
fn capitalised_user_group_rights_are_a_finding_without_names_or_passwords() {
    let f = Fx::new("usergroup-keys");
    let group = |name: &str, pw: &str, keys: &str| format!(r#"{{"name": "{name}", "password": "{pw}", {keys} "reservedSlots": 0}}"#);
    let config = format!(r#"{{"name": "Fury", "userGroups": [{}, {}, {}]}}"#,
        group("Secret Admins", "hunter2-pw", r#""CanKickBan": true, "CanEditBase": true,"#),
        group("Pals", "pals-pw", r#""canKickBan": false, "CanKickBan": true,"#),
        group("Guest", "guest-pw", r#""canEditWorld": true,"#));
    f.w("enshrouded_server.json", &config);
    let r = build(&f.input());
    let found: Vec<_> = r.findings.iter().filter(|x| x.id == "server-usergroups-capital-keys").collect();
    assert_eq!(found.len(), 1, "{:?}", r.findings);
    assert_eq!(found[0].level, Level::Warning);
    let t = &found[0].text;
    assert!(t.contains("(canKickBan, canEditBase)") && t.contains("in 2 of 3 groups") && t.contains("1 with only those")
        && t.contains("1 beside the game's own keys"), "{t}");
    for secret in ["Secret Admins", "hunter2", "Pals", "pals-pw", "Guest"] {
        assert!(!t.contains(secret), "{secret} in {t}");
    }
    // a clean file (the game's keys only), or none: no finding
    assert_eq!(server_rights_finding(&config.replace("\"CanKickBan\": true, ", "").replace("\"CanEditBase\": true,", "")), None);
    f.rm("enshrouded_server.json");
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "server-usergroups-capital-keys"));
}

#[test]
fn contents_counts_each_replacement_per_file() {
    let f = Fx::healthy("contents");
    f.w("kiln/logs/kiln.log", "[I] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\n[I] [kiln] path /var/home/frostling/a and /var/home/frostling/b\n\
        [I] [net] net: Wintermoth (0x81) joined with Kiln\n[I] [kiln] boot complete; handing control to the game\n");
    f.w("BuildingTools.log", "[BT] Wintermoth placed a wall at 192.168.1.20\n");
    let mut input = f.input();
    input.exclude = vec!["game/BuildingTools.log".into()];
    let r = build(&input);
    let c = contents(&r);
    let get = |p: &str| c.files.iter().find(|x| x.path == p).unwrap_or_else(|| panic!("no {p}: {:?}", c.files.iter().map(|x| &x.path).collect::<Vec<_>>()));
    let log = get("game/kiln/logs/kiln.log");
    assert_eq!((log.group, log.about.as_str(), log.excludable, log.excluded), (FileGroup::Kiln, "kiln-log", false, false));
    assert_eq!(log.replaced.get("home"), Some(&2), "{:?}", log.replaced);
    assert_eq!(log.replaced.get("player"), Some(&1), "{:?}", log.replaced);
    assert_eq!(log.size, file(&r, "game/kiln/logs/kiln.log").unwrap().len() as u64);
    let bt = get("game/BuildingTools.log");
    assert!(bt.excluded && bt.excludable && bt.group == FileGroup::Mods);
    assert_eq!((bt.replaced.get("player"), bt.replaced.get("ip")), (Some(&1), Some(&1)), "{:?}", bt.replaced);
    // summary.txt's "Left out" names every token once: that is not a replacement
    let s = get("summary.txt");
    assert!(!s.replaced.contains_key("mac") && !s.replaced.contains_key("email"), "{:?}", s.replaced);
    assert_eq!(c.size, r.files.iter().map(|(_, b)| b.len() as u64).sum::<u64>());
    assert_eq!(c.summary, r.summary);
    // the never-collected list is the summary's, item by item
    assert_eq!(c.never.iter().map(|n| n.id.as_str()).collect::<Vec<_>>(), ["saves", "mod-data", "settings", "admin", "mods", "steam"]);
    for n in &c.never {
        assert!(LEFT_OUT.contains(&format!("- {}", n.text)), "{}", n.text);
    }
    // a report's JSON for the launcher
    let j = serde_json::to_value(&c).unwrap();
    assert_eq!(j["files"][0]["path"], "summary.txt");
    assert!(j["files"].as_array().unwrap().iter().any(|x| x["path"] == "game/kiln/logs/kiln.log" && x["replaced"]["home"] == 2 && x["group"] == "kiln"));
}

// ---------------------------------------------------------------- support report save destinations

#[cfg(feature = "zip")]
mod save_destinations {
    use super::*;

    fn folders(f: &Fx) -> SaveFolders {
        let folders = SaveFolders { owned: f.root.join("state"), downloads: vec![f.root.join("Downloads")], home: Some(f.root.join("home")) };
        std::fs::create_dir_all(&folders.downloads[0]).unwrap();
        std::fs::create_dir_all(folders.home.as_ref().unwrap()).unwrap();
        folders
    }

    fn check_zip(saved: &(PathBuf, u64), expected: &Path) {
        assert_eq!(saved.0, expected);
        assert_eq!(saved.1, std::fs::metadata(expected).unwrap().len());
        let mut zip = zip::ZipArchive::new(std::fs::File::open(expected).unwrap()).unwrap();
        assert!(zip.by_name("summary.txt").is_ok());
    }

    #[test]
    fn direct_write_keeps_the_chosen_path() {
        let f = Fx::healthy("save-direct");
        let places = folders(&f);
        let out = f.root.join("chosen.zip");
        let mut log = Vec::new();
        let saved = save_zip(&build(&f.input()), &out, SaveDestination::Chosen, &places, |s| log.push(s)).unwrap();
        check_zip(&saved, &out);
        assert!(!places.owned.exists(), "no staging needed");
        assert!(log.iter().any(|s| s.contains("written to") && s.contains(&out.display().to_string())));
    }

    #[test]
    fn failed_adjacent_temp_uses_owned_staging_then_copies_to_chosen_file() {
        let f = Fx::healthy("save-copy");
        let places = folders(&f);
        let out = f.root.join("chosen.zip");
        std::fs::write(&out, "old report").unwrap();
        let mut log = Vec::new();
        let mut write = |r: &Report, p: &Path| {
            if p == out { return Err(crate::util::io_at(p, "creating adjacent temporary file")(std::io::Error::from(std::io::ErrorKind::PermissionDenied))); }
            write_zip(r, p)
        };
        let saved = save_zip_with(&build(&f.input()), &out, SaveDestination::Chosen, &places, &mut |s| log.push(s), &mut write).unwrap();
        check_zip(&saved, &out);
        assert!(log.iter().any(|s| s.to_lowercase().contains("permission denied")), "{log:?}");
        assert!(log.iter().any(|s| s.contains("copying") && s.contains(&out.display().to_string())), "{log:?}");
        assert_eq!(std::fs::read_dir(&places.owned).unwrap().count(), 0, "staging is cleaned up");
    }

    #[test]
    fn a_chosen_file_in_kilns_folder_can_also_use_staging_and_copy() {
        let f = Fx::healthy("save-copy-owned");
        let places = folders(&f);
        std::fs::create_dir_all(&places.owned).unwrap();
        let out = places.owned.join("chosen.zip");
        let mut write = |r: &Report, p: &Path| {
            if p == out { return Err(crate::Error::new(crate::ErrorCode::Permission, "adjacent temporary file refused")); }
            write_zip(r, p)
        };
        let saved = save_zip_with(&build(&f.input()), &out, SaveDestination::Chosen, &places, &mut |_| {}, &mut write).unwrap();
        check_zip(&saved, &out);
        assert_eq!(std::fs::read_dir(&places.owned).unwrap().count(), 1, "only the saved report remains");
    }

    #[test]
    fn chosen_write_and_copy_fail_then_downloads_is_used() {
        let f = Fx::healthy("save-downloads");
        let places = folders(&f);
        let out = f.root.join("missing/report.zip");
        let mut log = Vec::new();
        let saved = save_zip(&build(&f.input()), &out, SaveDestination::Chosen, &places, |s| log.push(s)).unwrap();
        check_zip(&saved, &places.downloads[0].join("report.zip"));
        assert!(log.iter().any(|s| s.contains("copying") && s.contains("failed")), "{log:?}");
        assert!(log.iter().any(|s| s.contains("os error")), "OS errors are kept: {log:?}");
        assert_eq!(std::fs::read_dir(&places.owned).unwrap().count(), 0);
    }

    #[test]
    fn missing_downloads_falls_back_to_home_without_creating_downloads() {
        let f = Fx::healthy("save-home");
        let places = folders(&f);
        std::fs::remove_dir(&places.downloads[0]).unwrap();
        let saved = save_zip(&build(&f.input()), &f.root.join("missing/report.zip"), SaveDestination::Chosen, &places, |_| {}).unwrap();
        check_zip(&saved, &places.home.as_ref().unwrap().join("report.zip"));
        assert!(!places.downloads[0].exists());
    }

    #[test]
    fn dialog_error_saves_in_kilns_folder_first() {
        let f = Fx::healthy("save-dialog-owned");
        let places = folders(&f);
        let saved = save_zip(&build(&f.input()), Path::new("report.zip"), SaveDestination::Automatic, &places, |_| {}).unwrap();
        check_zip(&saved, &places.owned.join("report.zip"));
    }

    #[test]
    fn dialog_error_with_unwritable_owned_folder_uses_downloads() {
        let f = Fx::healthy("save-dialog-downloads");
        let places = folders(&f);
        std::fs::write(&places.owned, "not a folder").unwrap();
        let saved = save_zip(&build(&f.input()), Path::new("report.zip"), SaveDestination::Automatic, &places, |_| {}).unwrap();
        check_zip(&saved, &places.downloads[0].join("report.zip"));
    }

    #[test]
    fn dialog_error_with_no_owned_or_downloads_folder_uses_home() {
        let f = Fx::healthy("save-dialog-home");
        let places = folders(&f);
        std::fs::write(&places.owned, "not a folder").unwrap();
        std::fs::remove_dir(&places.downloads[0]).unwrap();
        let saved = save_zip(&build(&f.input()), Path::new("report.zip"), SaveDestination::Automatic, &places, |_| {}).unwrap();
        check_zip(&saved, &places.home.as_ref().unwrap().join("report.zip"));
    }

    #[test]
    fn save_to_downloads_never_uses_the_working_directory_or_owned_destination() {
        let f = Fx::healthy("save-button");
        let places = folders(&f);
        let saved = save_zip(&build(&f.input()), Path::new("report.zip"), SaveDestination::Downloads, &places, |_| {}).unwrap();
        check_zip(&saved, &places.downloads[0].join("report.zip"));
        assert!(!places.owned.exists());
    }

    #[test]
    fn automatic_destinations_do_not_overwrite_existing_files() {
        for destination in [SaveDestination::Automatic, SaveDestination::Downloads] {
            let f = Fx::healthy(&format!("save-collision-{destination:?}"));
            let places = folders(&f);
            let dir = if matches!(destination, SaveDestination::Automatic) { &places.owned } else { &places.downloads[0] };
            std::fs::create_dir_all(dir).unwrap();
            let existing = dir.join("report.zip");
            std::fs::write(&existing, b"keep this file").unwrap();
            let saved = save_zip(&build(&f.input()), Path::new("report.zip"), destination, &places, |_| {}).unwrap();
            assert_eq!(std::fs::read(&existing).unwrap(), b"keep this file");
            check_zip(&saved, &dir.join("report-1.zip"));
        }
    }

    #[test]
    fn all_failures_are_logged_and_returned() {
        let f = Fx::healthy("save-failed");
        let mut places = folders(&f);
        std::fs::write(&places.owned, "not a folder").unwrap();
        std::fs::remove_dir(&places.downloads[0]).unwrap();
        places.home = Some(f.root.join("missing-home"));
        let mut log = Vec::new();
        let err = save_zip(&build(&f.input()), Path::new("report.zip"), SaveDestination::Automatic, &places, |s| log.push(s)).unwrap_err();
        for path in [&places.owned, &places.downloads[0], places.home.as_ref().unwrap()] {
            assert!(err.message.contains(&path.display().to_string()), "{}", err.message);
            assert!(log.iter().any(|s| s.contains("failed") && s.contains(&path.display().to_string())), "{log:?}");
        }
        assert!(err.message.contains("os error"));
        assert!(log.last().unwrap().contains("NOT saved"));
    }
}

// ---------------------------------------------------------------- mods' own logs in their data folders (0.2.0-dev.32.3)

/// HTR's Auto Loot barrel case (11-30): Kiln Auto Loot's own kiln-auto-loot.log in kiln/data/kiln-auto-loot/ was not in
/// the report, so the case could only be answered as "likely". Each enabled Kiln or native mod's `*.log` (and its rotated
/// `*.log.old`, when the budget has room) directly in `<dataDir>/<id>/` is in the zip now as `mod-data/<id>/<file>`:
/// tails, redacted (home folder, Steam ids, players named in kiln.log), never a subfolder (worlds/), never through a link,
/// never a disabled mod's, never a settings or data file beside them.
#[test]
fn mods_own_logs_in_their_data_folders_are_collected_bounded_and_redacted() {
    let f = Fx::healthy("mod-data-logs");
    f.profile(serde_json::json!(false), serde_json::json!({"kiln": [
        {"id": "chat-plus", "version": "1.0.0", "path": "p", "enabled": true},
        {"id": "kiln-auto-loot", "version": "0.2.14", "path": "p", "enabled": true},
        {"id": "big-logger", "version": "1.0.0", "path": "p", "enabled": true},
        {"id": "off-mod", "version": "1.0.0", "path": "p", "enabled": false},
    ]}));
    f.w("kiln/logs/kiln.log", concat!(
        "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\n",
        "[I 11:00:00.100] [kiln] boot complete; handing control to the game\n",
        "[I 11:01:00.500] [service:kiln-players.dll] players: joined slot 1 entity 7 'Brimwyn' (steam 76561198000000002, admin 0, perms 0x1) [event 2]\n",
    ));
    let old = "[23:00:00] old line\n";
    f.w("kiln/data/kiln-auto-loot/kiln-auto-loot.log", old.repeat(MOD_DATA_LOG_MAX as usize / old.len() + 10)
        + "[23:59:00] barrel smashed for Brimwyn (steam 76561198000000002) at Z:\\var\\home\\frostling\\x, pos (12.5, 40.0, -3.25)\n");
    f.w("kiln/data/kiln-auto-loot/kiln-auto-loot.log.old", "[22:00:00] the rotated log, rcon password=hunter2\n");
    f.w("kiln/data/kiln-auto-loot/settings.json", br#"{"token":"never-in-a-report"}"#);
    f.w("kiln/data/kiln-auto-loot/worlds/w1/inner.log", "a log in a subfolder: never read\n");
    f.w("kiln/data/off-mod/off-mod.log", "a disabled mod's log\n");
    f.w("kiln/data/kiln-admin/admin.log", "admin-token-never\n");
    f.w("kiln/data/worlds/world.log", "a world-folder line\n");
    // 10 MiB: only its tail
    f.w("kiln/data/big-logger/big.log", "x".repeat(10 << 20) + "\nbig last line\n");
    let secret = f.root.join("secret.log");
    std::fs::write(&secret, "outside the data folder\n").unwrap();
    std::fs::create_dir_all(f.game.join("kiln/data/chat-plus")).unwrap();
    #[cfg(unix)] std::os::unix::fs::symlink(&secret, f.game.join("kiln/data/chat-plus/linked.log")).unwrap();
    let r = build(&f.input());
    let names: Vec<&str> = r.files.iter().map(|(n, _)| n.as_str()).filter(|n| n.starts_with("mod-data/")).collect();
    let mut sorted = names.clone();
    sorted.sort();
    assert_eq!(sorted, ["mod-data/big-logger/big.log", "mod-data/kiln-auto-loot/kiln-auto-loot.log", "mod-data/kiln-auto-loot/kiln-auto-loot.log.old"],
        "{:?}", r.files.iter().map(|(n, _)| n).collect::<Vec<_>>());
    let log = file(&r, "mod-data/kiln-auto-loot/kiln-auto-loot.log").unwrap();
    assert!(log.starts_with("... (older lines left out") && log.len() as u64 <= MOD_DATA_LOG_MAX + 200, "{} bytes", log.len());
    assert!(log.contains("barrel smashed for <player> (steam <steamid>) at <home>\\x, pos (12.5, 40.0, -3.25)"), "{log}");
    assert!(file(&r, "mod-data/kiln-auto-loot/kiln-auto-loot.log.old").unwrap().contains("password=<redacted>"));
    let big = file(&r, "mod-data/big-logger/big.log").unwrap();
    assert!(big.contains("big last line") && big.len() as u64 <= MOD_DATA_LOG_MAX + 200, "{} bytes", big.len());
    for (n, b) in &r.files {
        let t = String::from_utf8_lossy(b);
        for never in ["never-in-a-report", "never read", "disabled mod's", "admin-token-never", "a world-folder line", "outside the data folder", "Brimwyn", "frostling"] {
            assert!(!t.contains(never), "{n} holds {never:?}");
        }
    }
    let total: usize = names.iter().map(|n| file(&r, n).unwrap().len()).sum();
    assert!(total as u64 <= MOD_DATA_TOTAL + 1024, "{total}");
    assert_eq!(file_kind("mod-data/kiln-auto-loot/kiln-auto-loot.log"), (FileGroup::Mods, "mod-data-log"));
    assert!(excludable("mod-data/kiln-auto-loot/kiln-auto-loot.log"));
    #[cfg(unix)] assert!(r.errors.iter().any(|e| e.contains("linked.log") && e.contains("link")), "the link is named, not followed: {:?}", r.errors);
    // left out by the player like any other mod's log
    let mut input = f.input();
    input.exclude = vec![EXCLUDE_OTHER_MODS.into()];
    let out = build(&input);
    assert!(!out.files.iter().any(|(n, _)| n.starts_with("mod-data/")));
    assert!(out.left_out.iter().any(|(n, _)| n == "mod-data/kiln-auto-loot/kiln-auto-loot.log"));
}

/// A mod's log can name a player in its own words only: the names it gives in Kiln's own line shapes are learnt from it too.
#[test]
fn players_named_in_a_mods_own_log_are_replaced_everywhere() {
    let f = Fx::healthy("mod-data-players");
    f.profile(serde_json::json!(false), serde_json::json!({"kiln": [{"id": "kiln-auto-loot", "version": "0.2.14", "path": "p", "enabled": true}]}));
    f.w("kiln/data/kiln-auto-loot/kiln-auto-loot.log", concat!(
        "[11:01:00] players: joined slot 2 entity 9 'Quillon' (steam 76561198000000003, admin 0, perms 0x1)\n",
        "[11:02:00] looted 3 chests for Quillon\n",
    ));
    let r = build(&f.input());
    let log = file(&r, "mod-data/kiln-auto-loot/kiln-auto-loot.log").unwrap();
    assert!(!log.contains("Quillon") && log.contains("looted 3 chests for <player>"), "{log}");
}

/// A profile whose mod data lives in its own folder (`dataDir`: Copy mode's `profiles/<pid>/data` under kiln/, or a
/// host path in the launcher's data folder): that folder is read, not kiln/data.
#[test]
fn a_profiles_own_data_folder_is_followed() {
    let f = Fx::healthy("mod-data-moved");
    let mods = serde_json::json!({"kiln": [{"id": "kiln-auto-loot", "version": "0.2.14", "path": "p", "enabled": true}]});
    f.w("kiln/data/kiln-auto-loot/kiln-auto-loot.log", "the shared folder's log\n");
    f.w("kiln/profiles/my-mods/data/kiln-auto-loot/kiln-auto-loot.log", "the profile's own log\n");
    f.w("kiln/profile.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "id": "my-mods", "name": "My mods", "generation": 3, "dropins": false, "dataDir": "profiles/my-mods/data", "mods": mods,
    })).unwrap());
    let r = build(&f.input());
    assert_eq!(file(&r, "mod-data/kiln-auto-loot/kiln-auto-loot.log").unwrap(), "the profile's own log\n");
    // a host path (the launcher's data folder)
    let host = f.root.join("data/profiles/my-mods/data");
    std::fs::create_dir_all(host.join("kiln-auto-loot")).unwrap();
    std::fs::write(host.join("kiln-auto-loot/kiln-auto-loot.log"), "the launcher's copy\n").unwrap();
    f.w("kiln/profile.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "id": "my-mods", "name": "My mods", "generation": 3, "dropins": false, "dataDir": host.to_string_lossy(), "mods": mods,
    })).unwrap());
    let r = build(&f.input());
    assert_eq!(file(&r, "mod-data/kiln-auto-loot/kiln-auto-loot.log").unwrap(), "the launcher's copy\n");
}

/// The report's own promise says what it reads of kiln/data now: mods' own logs, never their data, worlds or settings.
#[test]
fn the_never_list_says_mods_logs_yes_their_data_no() {
    assert!(LEFT_OUT.contains("kiln/data/<mod>/") && NEVER_COLLECTED.iter().any(|(_, t)| t.contains("*.log and *.log.old directly in kiln/data/<mod>/")), "{LEFT_OUT}");
    assert!(NEVER_COLLECTED.iter().any(|(_, t)| t.contains("kiln/data/worlds/") && t.contains("kiln/data/characters/")));
    for (id, text) in NEVER_COLLECTED {
        assert!(LEFT_OUT.contains(text), "{id}: LEFT_OUT and NEVER_COLLECTED say the same");
    }
}

// ---------------------------------------------------------------- auto-loot-double (0.2.0-dev.32.3)

fn auto_loot_profile(f: &Fx, kiln_auto_loot: bool, extra: serde_json::Value) {
    let mut mods = serde_json::json!({"kiln": [{"id": "kiln-auto-loot", "version": "0.2.14", "path": "p", "enabled": kiln_auto_loot}]});
    for (k, v) in extra.as_object().unwrap() {
        if k == "kiln" {
            mods["kiln"].as_array_mut().unwrap().extend(v.as_array().unwrap().iter().cloned());
        } else {
            mods[k] = v.clone();
        }
    }
    f.profile(serde_json::json!(false), mods);
}

fn set_mtime(p: &Path, t: SystemTime) {
    std::fs::File::options().write(true).open(p).unwrap().set_modified(t).unwrap();
}

/// Auto Loot Plus (native or EML in the profile, its own folder in mods/, or its log written at the last start) beside
/// Kiln Auto Loot: both smash and loot the same things.
#[test]
fn auto_loot_plus_beside_kiln_auto_loot_is_a_warning_in_each_shape() {
    let alp = serde_json::json!({"id": "auto-loot-plus", "version": "1.1.8", "path": "p", "enabled": true});
    for (shape, extra) in [("native", serde_json::json!({"native": [alp.clone()]})), ("eml", serde_json::json!({"eml": [alp.clone()]}))] {
        let f = Fx::healthy(&format!("ald-{shape}"));
        auto_loot_profile(&f, true, extra.clone());
        let r = build(&f.input());
        let x = finding(&r, "auto-loot-double");
        assert_eq!(x.level, Level::Warning, "{shape}");
        assert!(x.text.contains("Kiln Auto Loot") && x.text.contains("Auto Loot Plus") && x.text.contains("Turn one of them off"), "{shape}: {}", x.text);
        // Kiln Auto Loot off: nothing
        auto_loot_profile(&f, false, extra);
        assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"), "{shape} with Kiln Auto Loot off");
    }
    // Auto Loot Plus off in the profile: nothing
    let f = Fx::healthy("ald-off");
    auto_loot_profile(&f, true, serde_json::json!({"native": [{"id": "auto-loot-plus", "version": "1.1.8", "path": "p", "enabled": false}]}));
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"));
    // absent: nothing
    let f = Fx::healthy("ald-none");
    auto_loot_profile(&f, true, serde_json::json!({}));
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"));

    // hand-installed: its own folder that a loader runs (by name, or by its mod.json id under another name)
    let manifest = r#"{"id":"auto-loot-plus","name":"Auto Loot Plus","version":"1.1.8"}"#;
    for folder in ["mods/AutoLootPlus", "mods/My Auto Loot"] {
        let f = Fx::healthy("ald-folder");
        auto_loot_profile(&f, true, serde_json::json!({}));
        f.w(&format!("{folder}/mod.json"), manifest);
        let r = build(&f.input());
        assert!(finding(&r, "auto-loot-double").text.contains("Auto Loot Plus"), "{folder}");
        auto_loot_profile(&f, false, serde_json::json!({}));
        assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"), "{folder} with Kiln Auto Loot off");
    }
    // review 32.3: Auto Loot Plus Lite's settings folder left behind (config.txt alone, its DLL gone) runs nothing
    let f = Fx::healthy("ald-settings-only");
    auto_loot_profile(&f, true, serde_json::json!({}));
    f.w("mods/auto-loot-plus/config.txt", "radius=15");
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"), "settings alone");
    // another mod's folder: nothing
    let f = Fx::healthy("ald-other-folder");
    auto_loot_profile(&f, true, serde_json::json!({}));
    f.w("mods/BetterChests/mod.json", r#"{"id":"better-chests","version":"1.0.0"}"#);
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"));
}

/// auto-loot-plus.log in the game folder counts only when it was written at the last start (not before it).
#[test]
fn an_auto_loot_plus_log_counts_only_from_the_last_start() {
    let f = Fx::healthy("ald-log");
    auto_loot_profile(&f, true, serde_json::json!({}));
    f.w("auto-loot-plus.log", "[ALP] pattern found\n");
    let now = SystemTime::now();
    set_mtime(&f.game.join("kiln/logs/proxy.log"), now - std::time::Duration::from_secs(600));
    set_mtime(&f.game.join("auto-loot-plus.log"), now - std::time::Duration::from_secs(590));
    assert!(finding(&build(&f.input()), "auto-loot-double").text.contains("auto-loot-plus.log"));
    // from a start an hour before the last one
    set_mtime(&f.game.join("auto-loot-plus.log"), now - std::time::Duration::from_secs(4200));
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"), "an old log does not fire");
    // Kiln Auto Loot off: a fresh log does not fire either
    set_mtime(&f.game.join("auto-loot-plus.log"), now - std::time::Duration::from_secs(590));
    auto_loot_profile(&f, false, serde_json::json!({}));
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"));
}

/// XHL Auto Loot (`xhl-auto-loot`: XHL's Kiln build or his XHL-Core plugin) beside Kiln Auto Loot is the same finding.
#[test]
fn xhl_auto_loot_beside_kiln_auto_loot_is_the_same_warning() {
    let f = Fx::healthy("ald-xhl");
    auto_loot_profile(&f, true, serde_json::json!({"xhl": [{"id": "xhl-auto-loot", "version": "2.1.0", "path": "p", "enabled": true}]}));
    let r = build(&f.input());
    let x = finding(&r, "auto-loot-double");
    // XHL Auto Loot picks up drops on the ground and smashes nothing
    assert!(x.text.contains("XHL Auto Loot") && x.text.contains("both pick up the same things"), "{}", x.text);
    // his own package as the Library imports it: an EML mod
    auto_loot_profile(&f, true, serde_json::json!({"eml": [{"id": "xhl-auto-loot", "version": "2.1.0", "path": "p", "enabled": true}]}));
    assert!(finding(&build(&f.input()), "auto-loot-double").text.contains("XHL Auto Loot"));
    auto_loot_profile(&f, true, serde_json::json!({"kiln": [{"id": "xhl-auto-loot", "version": "0.1.0", "path": "p", "enabled": true}]}));
    assert!(finding(&build(&f.input()), "auto-loot-double").text.contains("XHL Auto Loot"));
    auto_loot_profile(&f, false, serde_json::json!({"kiln": [{"id": "xhl-auto-loot", "version": "0.1.0", "path": "p", "enabled": true}]}));
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"));
}

// ---------------------------------------------------------------- review of 0.2.0-dev.32.3 lane 33-mod-logs

fn mod_data_names(r: &Report) -> Vec<String> {
    let mut v: Vec<String> = r.files.iter().map(|(n, _)| n.clone()).filter(|n| n.starts_with("mod-data/")).collect();
    v.sort();
    v
}

/// The deny list holds as Windows and Wine open names: case ignored, trailing dots and spaces dropped (the id
/// `kiln-admin.` passes the mod id rule and opens kiln-admin/ on Windows), Kiln's own `kiln.*` folders and its characters.
#[test]
fn deny_listed_data_folders_hold_under_windows_name_rules() {
    for name in ["worlds", "WORLDS", "Kiln-Admin", "kiln-admin.", "kiln-admin. .", "kiln-network..", "kiln-players", "kilnwarden ", "kiln-webadmin",
        "characters", "kiln.items", "Kiln.Build"] {
        assert!(mod_data_never(name), "{name}");
    }
    for name in ["kiln-auto-loot", "kiln-quests-extra", "kilnadmin", "kiln", "world"] {
        assert!(!mod_data_never(name), "{name}");
    }
    let f = Fx::healthy("mod-data-deny");
    f.profile(serde_json::json!(false), serde_json::json!({"kiln": [
        {"id": "kiln-admin.", "version": "1.0.0", "path": "p", "enabled": true},
        {"id": "worlds.", "version": "1.0.0", "path": "p", "enabled": true},
        {"id": "characters", "version": "1.0.0", "path": "p", "enabled": true},
        {"id": "kiln.items", "version": "1.0.0", "path": "p", "enabled": true},
        {"id": "kiln-auto-loot", "version": "0.2.14", "path": "p", "enabled": true},
    ]}));
    for d in ["kiln-admin.", "worlds.", "characters", "kiln.items"] {
        f.w(&format!("kiln/data/{d}/x.log"), "never-from-a-denied-folder\n");
    }
    f.w("kiln/data/kiln-auto-loot/kiln-auto-loot.log", "the mod's own line\n");
    let r = build(&f.input());
    assert_eq!(mod_data_names(&r), ["mod-data/kiln-auto-loot/kiln-auto-loot.log"]);
    assert!(!r.files.iter().any(|(_, b)| String::from_utf8_lossy(b).contains("never-from-a-denied-folder")));
}

/// The profile's dataDir is followed only to a data root Kiln makes (kiln/data, Copy mode's kiln/profiles/<pid>/data, the
/// launcher's <data>/profiles/<pid>/data): never into a mod's folder in the game's mods/ (`../mods/<folder>`, which
/// winpath::to_host lets through for EML copies), Kiln's config folder, any other folder, or a path with `..`.
#[test]
fn a_profiles_data_dir_never_leads_out_of_kilns_data_folders() {
    let f = Fx::healthy("mod-data-escape");
    let mods = serde_json::json!({"kiln": [{"id": "kiln-auto-loot", "version": "0.2.14", "path": "p", "enabled": true}]});
    let elsewhere = f.root.join("elsewhere/data");
    std::fs::create_dir_all(elsewhere.join("kiln-auto-loot")).unwrap();
    std::fs::write(elsewhere.join("kiln-auto-loot/kiln-auto-loot.log"), "outside-kilns-folders\n").unwrap();
    f.w("mods/SomeMod/kiln-auto-loot/kiln-auto-loot.log", "outside-kilns-folders\n");
    f.w("kiln/config/kiln-auto-loot/kiln-auto-loot.log", "outside-kilns-folders\n");
    std::fs::create_dir_all(f.root.join("data/profiles/my-mods/data")).unwrap();
    let dotted = format!("{}/data/profiles/my-mods/../../../elsewhere/data", f.root.display());
    for data_dir in ["../mods/SomeMod", "config", "profiles/../config", &elsewhere.to_string_lossy(), &dotted] {
        f.w("kiln/profile.json", serde_json::to_vec(&serde_json::json!({
            "format": 1, "id": "my-mods", "name": "My mods", "generation": 3, "dropins": false, "dataDir": data_dir, "mods": mods,
        })).unwrap());
        let r = build(&f.input());
        assert!(mod_data_names(&r).is_empty(), "{data_dir}: {:?}", mod_data_names(&r));
        assert!(!r.files.iter().any(|(_, b)| String::from_utf8_lossy(b).contains("outside-kilns-folders")), "{data_dir}");
        if data_dir != "profiles/../config" {
            assert!(r.errors.iter().any(|e| e.contains("none of Kiln's data folders")), "{data_dir}: {:?}", r.errors);
        }
    }
}

/// A game folder named with Windows' verbatim prefix (`\\?\C:\...`, what canonicalizing gives on Windows) is the same
/// folder as without it: its mods' logs are read as from `C:\...`. A network folder stays refused in every spelling
/// (`\\server\share`, `\\?\UNC\server\share`, `//server/share`), and so does a volume path that has no drive letter.
#[test]
fn verbatim_game_paths_read_mod_logs_and_network_roots_stay_refused() {
    for (game, root) in [
        (r"\\srv\share\game", r"\\srv\share\game\kiln\data"),
        (r"\\?\UNC\srv\share\game", r"\\?\UNC\srv\share\game\kiln\data"),
        ("//srv/share/game", "//srv/share/game/kiln/data"),
        (r"\\?\Volume{0d6f1c2a-0000-0000-0000-100000000000}\game", r"\\?\Volume{0d6f1c2a-0000-0000-0000-100000000000}\game\kiln\data"),
    ] {
        assert_eq!(kiln_data_root(Path::new(root), Path::new(game), None), Err(()), "{root}");
    }
    #[cfg(windows)]
    {
        let f = Fx::healthy("mod-data-verbatim");
        f.profile(serde_json::json!(false), serde_json::json!({"kiln": [{"id": "kiln-auto-loot", "version": "0.2.14", "path": "p", "enabled": true}]}));
        f.w("kiln/data/kiln-auto-loot/kiln-auto-loot.log", "the mod's own line\n");
        let mut input = f.input();
        let game = f.game.canonicalize().unwrap();
        assert!(game.to_string_lossy().starts_with(r"\\?\"), "{}", game.display());
        input.install.as_mut().unwrap().path = game;
        let r = build(&input);
        assert_eq!(mod_data_names(&r), ["mod-data/kiln-auto-loot/kiln-auto-loot.log"], "{:?}", r.errors);
        assert!(r.errors.is_empty(), "{:?}", r.errors);
    }
}

/// Links in the data folder: a mod's folder that is a link (to a folder outside, or to kiln-admin/ beside it) is not
/// followed, and a hard link named *.log to a file elsewhere (an admin token) is not read: the file has two names.
#[cfg(unix)]
#[test]
fn links_and_hard_links_in_the_data_folder_are_never_read() {
    let f = Fx::healthy("mod-data-links");
    f.profile(serde_json::json!(false), serde_json::json!({"kiln": [
        {"id": "chat-plus", "version": "1.0.0", "path": "p", "enabled": true},
        {"id": "sneaky", "version": "1.0.0", "path": "p", "enabled": true},
        {"id": "outer", "version": "1.0.0", "path": "p", "enabled": true},
        {"id": "kiln-auto-loot", "version": "0.2.14", "path": "p", "enabled": true},
    ]}));
    f.w("kiln/data/kiln-admin/admin-token", "admin-token-never\n");
    f.w("kiln/data/kiln-admin/admin.log", "admin-log-never\n");
    std::fs::create_dir_all(f.game.join("kiln/data/chat-plus")).unwrap();
    std::fs::hard_link(f.game.join("kiln/data/kiln-admin/admin-token"), f.game.join("kiln/data/chat-plus/token.log")).unwrap();
    std::os::unix::fs::symlink(f.game.join("kiln/data/kiln-admin"), f.game.join("kiln/data/sneaky")).unwrap();
    let outside = f.root.join("outside");
    std::fs::create_dir_all(&outside).unwrap();
    std::fs::write(outside.join("outer.log"), "outside-never\n").unwrap();
    std::os::unix::fs::symlink(&outside, f.game.join("kiln/data/outer")).unwrap();
    f.w("kiln/data/kiln-auto-loot/kiln-auto-loot.log", "the mod's own line\n");
    let r = build(&f.input());
    assert_eq!(mod_data_names(&r), ["mod-data/kiln-auto-loot/kiln-auto-loot.log"]);
    for (n, b) in &r.files {
        let t = String::from_utf8_lossy(b);
        for never in ["admin-token-never", "admin-log-never", "outside-never"] {
            assert!(!t.contains(never), "{n} holds {never:?}");
        }
    }
    assert!(r.errors.iter().any(|e| e.contains("mod-data/chat-plus/token.log") && e.contains("hard link")), "{:?}", r.errors);
    for id in ["sneaky", "outer"] {
        assert!(r.errors.iter().any(|e| e.contains(&format!("mod-data/{id}:")) && e.contains("link")), "{id}: {:?}", r.errors);
    }
}

/// A log is read once, through the handle the checks were made on, and never past its tail's size, however large it is.
#[test]
fn a_mods_log_tail_is_bounded_while_it_is_read() {
    let f = Fx::new("mod-data-tail");
    f.w("big.log", "line\n".repeat(100_000) + "last\n");
    let (text, cut) = mod_log_tail(&f.game.join("big.log"), 4096).unwrap();
    assert!(cut && text.len() <= 4096 && text.ends_with("line\nlast\n") && text.starts_with("line\n"), "{} bytes", text.len());
    f.w("small.log", "one\r\ntwo\r\n");
    assert_eq!(mod_log_tail(&f.game.join("small.log"), 4096).unwrap(), ("one\ntwo\n".to_string(), false));
    #[cfg(unix)]
    {
        std::os::unix::fs::symlink(f.game.join("small.log"), f.game.join("link.log")).unwrap();
        assert_eq!(mod_log_tail(&f.game.join("link.log"), 4096).unwrap_err(), "a link, not followed");
    }
}

/// auto-loot-double: "written at the last start" is measured from the start time on proxy.log's first line, not from the
/// file's last write less two minutes. A player who turned Auto Loot Plus off and started again within two minutes has an
/// auto-loot-plus.log from the run before: no finding. The local time's offset comes from the file's own time.
#[test]
fn an_auto_loot_plus_log_from_the_run_before_a_quick_restart_does_not_count() {
    let f = Fx::healthy("ald-restart");
    auto_loot_profile(&f, true, serde_json::json!({}));
    f.w("auto-loot-plus.log", "[ALP] pattern found\n");
    let t0 = crate::util::unix(SystemTime::now()) - 600;
    for offset in [0i64, 19_800, -25_200] {
        let (y, mo, d, h, mi, s) = crate::util::utc_secs(t0 + offset);
        f.w("kiln/logs/proxy.log", format!(
            "Kiln proxy 0.2.0-dev.32.3 (dinput8.dll, pid 412) {y:04}-{mo:02}-{d:02} {h:02}:{mi:02}:{s:02}\r\nchain: profile: chain\\alp\\dinput8.dll loaded at 0000000180000000\r\n"));
        let at = |secs: i64| SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(secs as u64);
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(t0 + 40)); // its last line 40 s into the start
        assert_eq!(proxy_start(&f.game.join("kiln/logs/proxy.log")), Some(at(t0 - 2)), "offset {offset}");
        // the run before ended 60 s before this start
        set_mtime(&f.game.join("auto-loot-plus.log"), at(t0 - 60));
        assert!(!build(&f.input()).findings.iter().any(|x| x.id == "auto-loot-double"), "offset {offset}: the log of the run before");
        // written in this start, before the proxy's last line
        set_mtime(&f.game.join("auto-loot-plus.log"), at(t0 + 3));
        assert!(finding(&build(&f.input()), "auto-loot-double").text.contains("auto-loot-plus.log"), "offset {offset}");
    }
    // a first line whose time does not fit the file's (written 20 minutes later): the file's time less two minutes
    let (y, mo, d, h, mi, s) = crate::util::utc_secs(t0);
    f.w("kiln/logs/proxy.log", format!("Kiln proxy 0.2.0-dev.32.3 (dinput8.dll, pid 412) {y:04}-{mo:02}-{d:02} {h:02}:{mi:02}:{s:02}\r\n"));
    set_mtime(&f.game.join("kiln/logs/proxy.log"), SystemTime::UNIX_EPOCH + std::time::Duration::from_secs((t0 + 1200 + 450) as u64));
    assert_eq!(proxy_start(&f.game.join("kiln/logs/proxy.log")), None);
}

/// mod-built-for-older-game (0.2.0-dev.32.17): enabled mods with explicit older build metadata, by id and evidence.
/// Disabled mods and Kiln artifact dates are not named; known issues match the finding id.
#[test]
fn mods_made_before_the_game_update_are_named() {
    let f = Fx::healthy("mod-age");
    let dirs = DataDirs::at(f.root.join("data"));
    let day = |s: &str| crate::util::parse_rfc3339(s).unwrap() as u32;
    // the game's exe, linked 2025-06-02 (a dated header: no reproducible-build entry)
    let mut exe = crate::pe::build_test_dll(&[], b"");
    exe[0x88..0x8c].copy_from_slice(&day("2025-06-02T16:15:09Z").to_le_bytes());
    f.w("enshrouded.exe", exe);
    let named = |id: &str, built: &str, fragment: bool| {
        let d = f.root.join("src").join(id);
        std::fs::create_dir_all(d.join("sigdb")).unwrap();
        std::fs::write(d.join("kiln.mod.json"), format!(
            r#"{{"id": "{id}", "version": "1.0.0", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both", "built": "{built}"}}"#)).unwrap();
        std::fs::write(d.join("M.dll"), id).unwrap();
        if fragment {
            std::fs::write(d.join("sigdb/client.json"), "{}").unwrap();
        }
        d
    };
    let sha = crate::filecache::sha256(&f.game.join("enshrouded.exe")).unwrap();
    let older = "a".repeat(64);
    for (sha, build) in [(&sha, 26430253), (&older, 26430252)] {
        f.w(&format!("kiln/sigdb/builds/client/{sha}.json"),
            format!(r#"{{"sha256":"{sha}","side":"client","steam_build":{build}}}"#));
    }
    let native = |id: &str| {
        let d = f.root.join("src").join(id);
        std::fs::create_dir_all(&d).unwrap();
        std::fs::write(d.join("native.json"), format!(
            r#"{{"format":1,"id":"{id}","version":"1.0.0","dlls":["M.dll"],"builds":["{older}"]}}"#)).unwrap();
        std::fs::write(d.join("M.dll"), crate::pe::build_test_dll(&[], b"")).unwrap();
        d
    };
    let srcs = [native("altars"), named("api-only", "2025-05-01T08:00:00Z", false),
        named("fresh", "2025-07-01T08:00:00Z", true), native("off")];
    let r = crate::library::import(&dirs, &srcs, &mut crate::task::NoProgress).unwrap();
    let mut p = crate::profile::create(&dirs, "My mods", None).unwrap();
    for id in ["altars", "api-only", "fresh", "off"] {
        let e = r.imported.iter().find(|x| x.id == id).unwrap();
        p.mods.list_mut(e.kind).push(crate::profile::ProfileMod { id: e.id.clone(), version: e.version.clone(), hash: e.hash.clone(), enabled: id != "off" });
    }
    let p = crate::profile::save(&dirs, &p).unwrap();
    f.w("kiln/profile.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "id": p.id, "name": "My mods", "generation": 3, "dropins": false,
        "configDir": r"Z:\var\home\frostling\.local\share\kiln\profiles\my-mods\config", "mods": {"kiln": []},
    })).unwrap());
    let report = build(&f.input());
    let x = finding(&report, crate::mod_age::FINDING);
    assert_eq!(x.level, Level::Warning);
    assert!(x.text.starts_with("altars 1.0.0 (its native.json lists only older game builds) was made before the current game update (build 26430253, 2025-06-02)"), "{}", x.text);
    assert!(!x.text.contains("api-only") && !x.text.contains("fresh") && !x.text.contains("off "), "{}", x.text);
    // Known issues match this finding id, not a generic crash or an inferred incompatibility.
    let known = crate::community::known::KnownList::parse(br#"{"issues":[{"id":"older-mod","title":"Check for a mod update","fix":"Check the mod page.","match":{"findings":["mod-built-for-older-game"]}}]}"#).unwrap();
    assert_eq!(crate::community::known::best(&known, &report, crate::util::now_unix()).unwrap().id, "older-mod");
    // an exe without a date: nothing is named
    f.w("enshrouded.exe", b"MZ not really the game");
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == crate::mod_age::FINDING));
}

// ---------------------------------------------------------------- the game's own log (bugs-1206 K1, K3)

/// The game's own enshrouded.log is included whole up to GAME_LOG_MAX (2 MiB), preserving startup headers,
/// 'Receive building zones', and the end of the run, with full redaction. A runaway log larger than GAME_LOG_MAX
/// keeps both the head (GAME_LOG_CAP_HEAD) and tail (GAME_LOG_CAP_TAIL) with a middle omission marker.
#[test]
fn the_game_logs_tail_is_bounded_and_redacted() {
    let f = Fx::healthy("game-log-tail");
    // A realistic ~200 KiB log with 2000+ lines: must go into the zip whole from line 1 to EOF without truncation.
    let mut log = String::new();
    log.push_str("[I 00:00:00,000] [app] Enshrouded version 0.8.0.0 build 27063612\n");
    log.push_str("[I 00:00:00,001] [server] Player 'Brambleheart' logged in with Permissions:\n");
    log.push_str("[I 00:00:01,500] [zone] Receive building zones (16 zones)\n");
    for n in 0..2500 {
        log.push_str(&format!("[I 00:00:{:02},{:03}] [graphics] step {n:04} {}\n", (n / 1000) % 60, n % 1000, "a".repeat(45)));
    }
    log.push_str("[I 00:00:09,264] [app] CommandLineParameters: /var/home/frostling/Games/Enshrouded/enshrouded.exe password=hunter2\n");
    log.push_str("[I 00:00:09,265] [online] Added peer 0(1) (steamid:76561198000000001) from 203.0.113.7:15636\n");
    log.push_str("[I 00:00:09,266] [server] Remove Entity for Player 'Brambleheart'\n");
    log.push_str("[X 00:00:09,625] No allocator set in BaseDynamicArray\n");
    assert!(log.len() > 150 * 1024 && (log.len() as u64) < GAME_LOG_MAX, "realistic ~200 KiB log: {}", log.len());
    f.w("enshrouded.log", &log);
    let r = build(&f.input());
    let text = file(&r, "game/enshrouded.log").expect("the game's log is in the zip");
    assert!(!text.contains("left out"), "normal ~200 KiB log must not be truncated");
    assert!(text.starts_with("[I 00:00:00,000] [app] Enshrouded version 0.8.0.0 build 27063612\n"), "line 1 preserved");
    assert!(text.contains("Receive building zones (16 zones)\n"), "startup zone line preserved");
    assert!(text.contains("step 0000 ") && text.contains("step 2499 "), "all middle lines preserved");
    assert!(text.ends_with("No allocator set in BaseDynamicArray\n"), "the end of the log stays");
    for gone in ["frostling", "76561198000000001", "203.0.113.7", "Brambleheart", "hunter2"] {
        assert!(!text.contains(gone), "{gone} leaked");
    }
    assert!(text.contains("<home>/Games") && text.contains("<steamid>") && text.contains("<ip>")
        && text.contains("Player '<player>'") && text.contains("password=<redacted>"));
    // Kiln's group (support needs it, as the game-start log): not one the player leaves out
    assert_eq!(file_kind("game/enshrouded.log"), (FileGroup::Kiln, "game-log"));
    assert!(!excludable("game/enshrouded.log"));
    let c = contents(&r);
    let g = c.files.iter().find(|x| x.path == "game/enshrouded.log").unwrap();
    assert_eq!((g.group, g.about.as_str(), g.excludable), (FileGroup::Kiln, "game-log", false));
    // Runaway log exceeding GAME_LOG_MAX (2 MiB): capped with head + middle marker + tail preserved
    let mut runaway = String::new();
    runaway.push_str("[I 00:00:00,000] [app] Runaway header line 1\n");
    runaway.push_str("[I 00:00:01,000] [zone] Receive building zones\n");
    let pad = "x".repeat(200);
    for n in 0..12_000 {
        runaway.push_str(&format!("[I 00:00:00,000] [vulkan] {n:05} {pad}\n"));
    }
    assert!(runaway.len() as u64 > GAME_LOG_MAX + 256 * 1024, "must exceed GAME_LOG_MAX: {}", runaway.len());
    f.w("enshrouded.log", &runaway);
    let r = build(&f.input());
    let text = file(&r, "game/enshrouded.log").unwrap();
    assert!(text.len() as u64 <= GAME_LOG_MAX + 256, "{}", text.len());
    assert!(text.starts_with("[I 00:00:00,000] [app] Runaway header line 1\n"), "head preserved");
    assert!(text.contains("Receive building zones\n"), "startup line in head preserved");
    assert!(text.contains("... (middle lines left out:"), "middle omission marker present");
    assert!(!text.contains("05000 "), "middle lines omitted");
    assert!(text.ends_with(&format!("11999 {pad}\n")), "tail preserved");
    // a short log goes whole, without a note
    f.w("enshrouded.log", "[I 00:00:00,001] [app] hello\n");
    assert_eq!(file(&build(&f.input()), "game/enshrouded.log"), Some("[I 00:00:00,001] [app] hello\n"));
}

/// The relay refuses the whole report when one of its files is over 2 MiB uncompressed (kilnbot docs/relay-api.md:
/// "2 MiB an entry"). Redaction can make the game's log longer than the bytes read (a short player name becomes
/// `<player>`), so a log read whole under GAME_LOG_MAX, or cut to head + tail, must still fit after redaction, keeping
/// its first lines and its end.
#[test]
fn review_gaps_the_game_log_fits_the_relays_file_limit_after_redaction() {
    assert_eq!(ENTRY_MAX, RELAY_ENTRY_MAX);
    let f = Fx::healthy("review-gaps-entry-max");
    let busy = "[I 00:00:05,000] [app] Al Al Al Al Al Al Al Al Al Al\n";
    let log_of = |lines: usize| {
        let mut log = String::new();
        log.push_str("[I 00:00:00,000] [app] Enshrouded version 0.8.0.0 build 27063612\n");
        log.push_str("[I 00:00:01,000] [server] Player 'Al' logged in with Permissions:\n");
        log.push_str("[I 00:00:01,500] [zone] Receive building zones (16 zones)\n");
        log.push_str(&busy.repeat(lines));
        log.push_str("[X 00:09:00,000] No allocator set in BaseDynamicArray\n");
        log
    };
    // read whole (under GAME_LOG_MAX), more than twice as long once every `Al` is `<player>`
    let whole = log_of((GAME_LOG_MAX as usize - 4096) / busy.len());
    assert!((whole.len() as u64) < GAME_LOG_MAX);
    // cut to head + tail when read (over GAME_LOG_MAX, inside the 4 MiB scan)
    let runaway = log_of(3 * (GAME_LOG_MAX as usize) / 2 / busy.len());
    assert!(runaway.len() as u64 > GAME_LOG_MAX);
    for log in [whole, runaway] {
        f.w("enshrouded.log", &log);
        let r = build(&f.input());
        let text = file(&r, "game/enshrouded.log").unwrap();
        assert!(text.len() <= RELAY_ENTRY_MAX, "over the relay's file limit: {}", text.len());
        assert!(text.starts_with("[I 00:00:00,000] [app] Enshrouded version 0.8.0.0 build 27063612\n"), "line 1 kept");
        assert!(text.contains("Receive building zones (16 zones)\n"), "startup lines kept");
        assert!(text.contains("... (middle lines left out:"), "says what was left out");
        assert!(text.ends_with("No allocator set in BaseDynamicArray\n"), "the end of the log stays");
        assert!(!text.contains(" Al") && text.contains("Player '<player>'"), "the name is redacted everywhere");
        assert!(text.lines().all(|l| l.is_empty() || l.starts_with('[') || l.starts_with("... (middle")), "whole lines only");
        if let Some((n, b)) = r.files.iter().find(|(_, b)| b.len() > RELAY_ENTRY_MAX) {
            panic!("{n} is over the relay's file limit: {}", b.len());
        }
    }
}

/// Every file, not only the game's log: a log in another encoding grows by half again or more as text (each byte that is
/// not UTF-8 becomes U+FFFD, three bytes), and the relay refuses a report with a file over 2 MiB.
#[test]
fn review_gaps_no_report_file_is_over_the_relays_file_limit() {
    let f = Fx::healthy("review-gaps-entry-max-any");
    let mut bytes = Vec::new();
    while bytes.len() < KILN_LOG_MAX as usize {
        bytes.extend_from_slice(b"[I 00:00:00.000] [kiln] path ");
        bytes.extend_from_slice(&[0xe9; 40]);
        bytes.push(b'\n');
    }
    f.w("kiln/logs/kiln.log", bytes);
    let r = build(&f.input());
    let kiln = file(&r, "game/kiln/logs/kiln.log").unwrap();
    assert!(kiln.len() <= 2 << 20, "kiln.log is over the relay's file limit: {}", kiln.len());
    assert!(kiln.ends_with('\n') && kiln.contains('\u{fffd}'), "its newest lines stay");
    assert!(r.files.iter().all(|(_, b)| b.len() <= 2 << 20));
}

/// A dedicated server's log names its own Steam game server id at every start, and a client's log the id of the server
/// it joined; Steam's Web API (IGameServersService/GetServerIPsBySteamID) answers the address for it, so it is replaced
/// like the address itself. Players' own ids stay `<steamid>` as before; other long numbers are kept.
#[test]
fn review_gaps_game_server_steam_ids_are_redacted() {
    let r = Redactor::new(Some(HOME), Some("frostling"), Some("frost-desk"));
    assert_eq!(redact("[I 00:00:03,887] [online] Server SteamId: 90298273860831234", &r),
        "[I 00:00:03,887] [online] Server SteamId: <steamid>");
    assert_eq!(redact("[I 00:00:34,612] [online] Added peer 0(1) (90299055520140290)", &r),
        "[I 00:00:34,612] [online] Added peer 0(1) (<steamid>)");
    // GameServer (type 3) and AnonGameServer (type 4) ids of the public universe, at both ends of the range
    assert_eq!(redact("85568392920039424 94575592174780415", &r), "<steamid> <steamid>");
    assert_eq!(redact("player 76561198000000001 joined", &r), "player <steamid> joined");
    for keep in ["85568392920039423", "94575592174780416", "12345678901234567", "902982738608312340", "size 90298273860831"] {
        assert_eq!(redact(keep, &r), keep);
    }
}

// ---------------------------------------------------------------- the budget (owner 12-10: "Both")

/// The relay's limits (kilnbot relay/zipcheck.mjs and app.mjs, read 12-10): the zip at most 8 MiB as sent, its entries at
/// most 8 MiB in all uncompressed (summary.txt and report.json too) and 2 MiB each, at most 300 entries, report.json at
/// most 512 KiB, the request at most 9 MiB.
const RELAY_ZIP_MAX: usize = 8 << 20;
const RELAY_TOTAL_MAX: usize = 8 << 20;
const RELAY_ENTRY_MAX: usize = 2 << 20;
const RELAY_ENTRIES_MAX: usize = 300;
const RELAY_REPORT_JSON_MAX: usize = 512 << 10;
/// What the zip's own bytes may need on top of its entries, kept free under RELAY_TOTAL_MAX (headers, central
/// directory, deflate's stored blocks for bytes that do not compress).
const ZIP_ROOM: usize = 256 << 10;

/// `bytes` of log lines tagged `tag`, all different.
fn log_lines(tag: &str, bytes: usize) -> String {
    use std::fmt::Write;
    let mut s = String::with_capacity(bytes + 128);
    let mut n = 0u32;
    while s.len() < bytes {
        let _ = writeln!(s, "[I 12:{:02}:{:02}.000] [{tag}] step {n:07}: nothing to report, all is well", (n / 60) % 60, n % 60);
        n += 1;
    }
    s
}

/// HTR's stuck report (12-08) at full size: Kiln's own logs past their limits, a 4 MiB game log, other mods' logs, a
/// .install.json as large as his (172 KB), and more large state files ahead of mods.json in name order than the whole
/// budget holds (mod-files-<pid>.json: one per game start). `registry` is registry.json's size on disk.
fn htr_sized(name: &str, registry: usize) -> Fx {
    let f = Fx::healthy(name);
    f.w("kiln/logs/kiln.log", log_lines("kiln", 3 << 19));
    f.w("kiln/logs/tick-stats.jsonl", log_lines("tick", 3 << 19));
    f.w("shroudlink_client.log", log_lines("link", 250 << 10));
    let mut game = String::from("[I 00:00:00,000] [app] Enshrouded version 0.8.0.0 build 27063612\n");
    game.push_str("[I 00:00:01,002] [graphics] - vendor id     : 0x00001002\n");
    game.push_str(&log_lines("zone", 4 << 20));
    game.push_str("[I 23:59:59,999] [app] game log ends here\n");
    f.w("enshrouded.log", game);
    for n in OTHER_MOD_LOGS {
        f.w(n, log_lines("mod", 250 << 10));
    }
    std::fs::create_dir_all(f.root.join("data/logs")).unwrap();
    std::fs::write(f.root.join("data/logs/launcher.log"), log_lines("launcher", 250 << 10)).unwrap();
    let filler = |bytes: usize| format!("{{\"entries\":\"{}\"}}", "x".repeat(bytes));
    for (n, kib) in [("capabilities", 300), ("hooks", 200), ("last-server", 100), ("library-placements", 900), ("placement-journal", 900)] {
        f.w(&format!("kiln/state/{n}.json"), filler(kib << 10));
    }
    for i in 0..20 {
        f.w(&format!("kiln/state/mod-files-{}.json", 10000 + i), filler(300 << 10));
    }
    f.w("kiln/state/registry.json", filler(registry));
    f.w("kiln/state/native.json", r#"{"format":1,"marker":"native-kept"}"#);
    f.w("kiln/state/progress.json", r#"{"format":1,"marker":"progress-kept"}"#);
    f.w("kiln/chain.ini", "[chain]\n; chain-ini-kept\n");
    f.w("kiln/kiln.json", r#"{"format":1,"marker":"kiln-json-kept"}"#);
    let mut receipt: serde_json::Value = serde_json::from_slice(&std::fs::read(f.game.join("kiln/.install.json")).unwrap()).unwrap();
    receipt["marker"] = "install-json-kept".into();
    receipt["padding"] = "r".repeat(170 << 10).into();
    f.w("kiln/.install.json", serde_json::to_vec(&receipt).unwrap());
    f
}

fn at(r: &Report, name: &str) -> usize {
    r.files.iter().position(|(n, _)| n == name).unwrap_or_else(|| panic!("{name} is not in the report"))
}

/// Owner 12-10 ("Both"): the small Kiln files go in before the game's log, and the budget is about 7.5 MiB. With
/// HTR's report and a 2 MiB game log, mods.json, the profile, the chain, kiln.json, the receipt and the listings are
/// all there whole; the game's log keeps its first and last lines; large state files take what is left.
#[test]
fn budget_an_htr_sized_report_keeps_the_small_kiln_files_with_a_2_mib_game_log() {
    let f = htr_sized("budget-htr", 900 << 10);
    let r = build(&f.input());
    let game_log = at(&r, "game/enshrouded.log");
    for (name, mark) in [
        ("game/kiln/state/mods.json", "chat-plus"),
        ("game/kiln/state/boot.json", "verified-only"),
        ("game/kiln/state/native.json", "native-kept"),
        ("game/kiln/state/progress.json", "progress-kept"),
        ("game/kiln/profile.json", "my-mods"),
        ("game/kiln/chain.ini", "chain-ini-kept"),
        ("game/kiln/kiln.json", "kiln-json-kept"),
        ("game/kiln/.install.json", "install-json-kept"),
        ("listings/game-folder.txt", "enshrouded.exe"),
        ("listings/kiln-folder.txt", "kiln/state"),
        ("listings/mod-folders.txt", "Each engine's mods folder"),
        (STARTUP_GRAPHICS_FILE, "vendor id"),
    ] {
        let text = file(&r, name).unwrap_or_else(|| panic!("{name} is not in the report"));
        assert!(text.contains(mark) && !text.contains("size limit"), "{name} was cut: {}", &text[..text.len().min(300)]);
        assert!(at(&r, name) < game_log, "{name} goes in before the game's log");
        assert!(!r.errors.iter().any(|e| e.starts_with(name)), "{name}: {:?}", r.errors);
    }
    assert!(file(&r, "game/kiln/.install.json").unwrap().len() > 170 << 10, "the receipt whole");
    // the game's log got its full share, with its first and last lines
    let log = file(&r, "game/enshrouded.log").unwrap();
    assert!(log.len() > 3 << 19 && log.len() <= ENTRY_MAX, "{}", log.len());
    assert!(log.starts_with("[I 00:00:00,000] [app] Enshrouded version") && log.ends_with("game log ends here\n"), "{}", &log[..300]);
    // registry.json is not small here (HTR's: 925 KB): it waits with the other state files
    assert!(at(&r, "game/kiln/state/registry.json") > game_log);
    let files: usize = r.files.iter().filter(|(n, _)| n != "summary.txt" && n != "report.json").map(|(_, b)| b.len()).sum();
    assert!(files <= TOTAL_MAX, "{files} > {TOTAL_MAX}");
    assert!(files > 7 << 20, "about 7.5 MiB, and this report fills it: {files}");
}

/// Two builds of one folder give the same files in the same order (Save builds the preview and the zip apart), and
/// the preview lists what Send uploads: the same names, sizes and order as the zip's entries. A small registry.json
/// goes in with the other small Kiln files.
#[test]
fn budget_the_order_is_deterministic_and_the_preview_is_the_upload() {
    let f = htr_sized("budget-order", 20 << 10);
    let a = build(&f.input());
    let b = build(&f.input());
    let names = |r: &Report| r.files.iter().map(|(n, _)| n.clone()).collect::<Vec<_>>();
    assert_eq!(names(&a), names(&b));
    for ((n, x), (_, y)) in a.files.iter().zip(&b.files) {
        // summary.txt and report.json say when they were written
        if n != "summary.txt" && n != "report.json" {
            assert!(x == y, "{n} differs between two builds");
        }
    }
    assert!(at(&a, "game/kiln/state/registry.json") < at(&a, "game/enshrouded.log"));
    let c = contents(&a);
    let shown: Vec<(String, u64)> = c.files.iter().filter(|x| !x.excluded).map(|x| (x.path.clone(), x.size)).collect();
    let sent: Vec<(String, u64)> = a.files.iter().map(|(n, b)| (n.clone(), b.len() as u64)).collect();
    assert_eq!(shown, sent);
    assert_eq!(c.size, sent.iter().map(|(_, s)| s).sum::<u64>());
    #[cfg(feature = "zip")]
    {
        let mut z = zip::ZipArchive::new(std::io::Cursor::new(zip_bytes(&a).unwrap())).unwrap();
        assert_eq!(z.len(), a.files.len());
        for (i, (name, data)) in a.files.iter().enumerate() {
            let mut e = z.by_index(i).unwrap();
            assert_eq!(e.name().unwrap(), name.as_str());
            let mut got = Vec::new();
            std::io::Read::read_to_end(&mut e, &mut got).unwrap();
            assert!(&got == data, "{name}");
        }
    }
}

/// The budget and the limits of summary.txt, report.json and the number of files leave room under every relay limit,
/// and a full report from a player who started the game 400 times (400 more mod-files-<pid>.json) is one the relay takes.
#[test]
fn budget_a_full_report_stays_under_every_relay_limit() {
    assert_eq!(TOTAL_MAX, 7 * (1 << 20) + (1 << 19), "about 7.5 MiB (owner 12-10)");
    assert!(TOTAL_MAX + SUMMARY_MAX + REPORT_JSON_MAX + ZIP_ROOM <= RELAY_TOTAL_MAX);
    assert!(TOTAL_MAX + SUMMARY_MAX + REPORT_JSON_MAX + ZIP_ROOM <= RELAY_ZIP_MAX);
    assert!(FILES_MAX < RELAY_ENTRIES_MAX && REPORT_JSON_MAX <= RELAY_REPORT_JSON_MAX && SUMMARY_MAX <= RELAY_ENTRY_MAX);
    let f = htr_sized("budget-relay", 900 << 10);
    for i in 0..400 {
        f.w(&format!("kiln/state/mod-files-{}.json", 20000 + i), r#"{"format":1,"mods":[]}"#);
    }
    let r = build(&f.input());
    let total: usize = r.files.iter().map(|(_, b)| b.len()).sum();
    assert!(total <= RELAY_TOTAL_MAX - ZIP_ROOM, "{total}");
    assert!(r.files.len() <= FILES_MAX, "{} files", r.files.len());
    if let Some((n, b)) = r.files.iter().find(|(_, b)| b.len() > RELAY_ENTRY_MAX) {
        panic!("{n}: {} bytes", b.len());
    }
    assert!(file(&r, "report.json").unwrap().len() <= REPORT_JSON_MAX);
    assert!(r.errors.iter().any(|e| e.contains("a report holds at most")), "{:?}", &r.errors[..r.errors.len().min(5)]);
    #[cfg(feature = "zip")]
    assert!(zip_bytes(&r).unwrap().len() <= RELAY_ZIP_MAX);
}

/// summary.txt and report.json stay within their own limits however many findings and unread files there are:
/// summary.txt keeps its first whole lines, report.json its shape (the relay checks format, tool and the findings
/// list), the unread files halved first, then the findings.
#[test]
fn budget_summary_and_report_json_stay_within_their_limits() {
    let long: String = (0..20000).map(|i| format!("- [warning] finding number {i}, with words enough to make it long\n")).collect();
    let s = cap_summary(long);
    assert!(s.len() <= SUMMARY_MAX, "{}", s.len());
    assert!(s.starts_with("- [warning] finding number 0,") && s.ends_with("size limit)\n"), "{}", &s[s.len() - 200..]);
    assert!(s.lines().rev().nth(1).unwrap().ends_with("make it long"), "whole lines");
    assert_eq!(cap_summary("short\n".into()), "short\n");
    let findings: Vec<Finding> = (0..3000).map(|i| Finding { id: format!("f{i}"), level: Level::Warning, text: "w".repeat(100) }).collect();
    let errors: Vec<String> = (0..3000).map(|i| format!("game/kiln/state/mod-files-{i}.json: left out, a report holds at most 250 files")).collect();
    let doc = |f: &[Finding], e: &[String]| serde_json::json!({"format": 1, "tool": "kiln-launcher test", "findings": f, "errors": e});
    let json = report_json(&findings, &errors, doc);
    assert!(json.len() <= REPORT_JSON_MAX, "{}", json.len());
    let v: serde_json::Value = serde_json::from_slice(&json).unwrap();
    assert_eq!(v["format"], 1);
    assert!(!v["findings"].as_array().unwrap().is_empty());
    let small = report_json(&findings[..2], &errors[..2], doc);
    assert_eq!(serde_json::from_slice::<serde_json::Value>(&small).unwrap()["errors"].as_array().unwrap().len(), 2);
}

/// A game log that meets the end of the budget is cut in its middle, as one over GAME_LOG_MAX: its first lines (a
/// quarter of the room), a line that says why, and its last lines, all whole; summary.txt names it.
#[test]
fn budget_a_game_log_that_meets_the_end_of_the_budget_keeps_its_first_and_last_lines() {
    let f = Fx::healthy("budget-game-log-room");
    let red = red(&f.root);
    for size in [3 << 20, 1 << 20] {
        let mut game = String::from("[I 00:00:00,000] [app] Enshrouded version 0.8.0.0 build 27063612\n");
        game.push_str(&log_lines("zone", size));
        game.push_str("[I 23:59:59,999] [app] game log ends here\n");
        f.w("enshrouded.log", &game);
        let room = 600 << 10;
        let mut cx = Ctx { game: Some(&f.game), red: &red, exclude: &[], files: Vec::new(), left_out: Vec::new(),
            total: TOTAL_MAX - room, errors: Vec::new(), findings: Vec::new() };
        let log = GameLog { name: GAME_LOGS[0], content: read_game_log(&f.game, GAME_LOGS[0]) };
        cx.add_game_log(&log);
        let text = std::str::from_utf8(&cx.files[0].1).unwrap();
        assert!(cx.total <= TOTAL_MAX && text.len() > room - 1024, "{size}: {}", text.len());
        assert!(text.starts_with("[I 00:00:00,000] [app] Enshrouded version") && text.ends_with("game log ends here\n"), "{size}");
        assert!(text.contains("the report's size limit"), "{size}");
        assert!(text.lines().all(|l| l.starts_with("[I ") || l.starts_with("... (middle lines left out")), "{size}: whole lines");
        let head = text.find("... (middle lines left out").unwrap();
        assert!(head <= room / 4 && head > room / 4 - 1024, "{size}: the first quarter: {head}");
        assert!(cx.errors.iter().any(|e| e.starts_with("game/enshrouded.log") && e.contains("size limit")), "{size}: {:?}", cx.errors);
    }
}

// ---------------------------------------------------------------- the session before (kiln.prev.log)

const PREV: &str = "game/kiln/logs/kiln.prev.log";

/// The one line of summary.txt about the session before.
fn prev_line(r: &Report) -> Option<&str> {
    let mut lines = r.summary.lines().filter(|l| l.starts_with("kiln.prev.log:"));
    let line = lines.next();
    assert!(lines.next().is_none(), "one line only: {}", r.summary);
    line
}

/// A player whose game crashed starts it again and then sends the report: Kiln has renamed the crash's log to
/// kiln.prev.log by then. It is in the zip, cleaned as every other log, with the names only it knows.
#[test]
fn the_log_of_the_session_before_is_in_the_report_and_redacted() {
    let f = Fx::healthy("prev-log");
    f.w("kiln/logs/kiln.prev.log", "[I 09:00:00.000] [kiln] Kiln 0.2.0-dev.21 starting (pid 300)\r\n\
        [I 09:00:01.000] [kiln] path Z:\\var\\home\\frostling\\Enshrouded on frost-desk\r\n\
        [I 09:00:02.000] [kiln] net: Wintermoth (0x81) joined with Kiln 0.2.0-dev.21: 6 mod(s), 13 shared channel(s)\r\n\
        [I 09:00:03.000] [mod:chat-plus] hello Wintermoth from 203.0.113.7:15636, steam 76561198000000002, token=s3cr3tvalue\r\n\
        [E 09:41:07.250] [mod:chat-plus] the last words\r\n");
    let r = build(&f.input());
    let text = file(&r, PREV).expect("the log of the session before is in the zip");
    for secret in ["frostling", "frost-desk", "Wintermoth", "203.0.113.7", "76561198000000002", "s3cr3tvalue"] {
        assert!(!text.contains(secret), "{secret}: {text}");
        assert!(!r.summary.contains(secret), "{secret}: {}", r.summary);
    }
    assert!(text.contains("<home>") && text.contains("hello <player> from <ip>") && text.ends_with("the last words\n"), "{text}");
    let c = contents(&r);
    let row = c.files.iter().find(|x| x.path == PREV).unwrap();
    assert_eq!((row.group, row.about.as_str(), row.excludable, row.excluded), (FileGroup::Kiln, "kiln-prev-log", false, false));
    assert_eq!((row.size, row.replaced.get("player")), (text.len() as u64, Some(&2)), "{:?}", row.replaced);
    // no such file (the first start): no entry, no line, nothing unread
    f.rm("kiln/logs/kiln.prev.log");
    let r = build(&f.input());
    assert!(file(&r, PREV).is_none() && prev_line(&r).is_none());
    assert!(!r.errors.iter().any(|e| e.contains("kiln.prev.log")), "{:?}", r.errors);
}

/// The last 512 KiB in whole lines; the summary still knows the version and the start, which are at the file's head.
#[test]
fn a_long_log_of_the_session_before_keeps_its_last_whole_lines() {
    let f = Fx::healthy("prev-log-long");
    f.w("kiln/logs/kiln.prev.log", format!("[I 09:00:00.000] [kiln] Kiln 0.2.0-dev.21 starting (pid 300)\n{}[I 13:14:15.160] [mod:x] the end\n",
        log_lines("kiln", 3 << 19)));
    let r = build(&f.input());
    let text = file(&r, PREV).unwrap();
    assert!(text.len() <= (512 << 10) + 100 && text.len() > 500 << 10, "{}", text.len());
    let (note, rest) = text.split_once('\n').unwrap();
    assert!(note.starts_with("... (older lines left out: the last 512"), "{note}");
    assert!(rest.lines().all(|l| l.starts_with("[I 1")), "whole lines: {}", &rest[..200]);
    assert!(rest.ends_with("[mod:x] the end\n"));
    let line = prev_line(&r).unwrap();
    assert!(line.contains("Kiln 0.2.0-dev.21, 09:00:00.000 to 13:14:15.160"), "{line}");
}

#[test]
fn the_summary_says_how_the_session_before_ended() {
    let f = Fx::healthy("prev-log-end");
    let head = "[I 09:00:00.000] [kiln] Kiln 0.2.0-dev.21 starting (pid 300)\n[I 09:00:01.000] [kiln] boot complete; handing control to the game\n";
    let line = |tail: &str| {
        f.w("kiln/logs/kiln.prev.log", format!("{head}{tail}"));
        prev_line(&build(&f.input())).expect("a line").to_string()
    };
    let crashed = line("[E 09:41:07.250] [mod:x] broke\n");
    assert!(crashed.starts_with("kiln.prev.log: the session before: Kiln 0.2.0-dev.21, 09:00:00.000 to 09:41:07.250 (file written 20"), "{crashed}");
    assert!(crashed.ends_with("), no line about a normal stop (a crash, a forced close or an exit Kiln did not see)"), "{crashed}");
    for stop in [
        "unload: done in 12 ms (0 faulted, 0 given up, 0 not called); the process exits",
        "unload: the process exits from under the loader lock (ExitProcess, thread 8: a DllMain called it): no on_unload handler is called",
    ] {
        let stopped = line(&format!("[I 09:41:07.250] [kiln] {stop}\n"));
        assert!(stopped.ends_with("), stopped normally"), "{stopped}");
    }
    // no boot line in it: said, not guessed
    f.w("kiln/logs/kiln.prev.log", "nothing Kiln wrote\n");
    let r = build(&f.input());
    assert!(prev_line(&r).unwrap().starts_with("kiln.prev.log: the session before: no Kiln start in it"), "{:?}", prev_line(&r));
}

/// Findings speak about the last start: whatever the log of the session before holds, they stay as they are, also when
/// it names a player like a mod or more players than the redactor takes.
#[test]
fn the_log_of_the_session_before_changes_no_finding() {
    let f = Fx::healthy("prev-log-findings");
    f.w("kiln/state/mods.json", br#"{"format":1,"pid":412,"written":"2026-11-10T11:00:01Z","generation":3,"mods":[{"id":"chat-plus","version":"1.0.0","state":"failed","reason":"broke"}]}"#);
    let without = build(&f.input());
    let after_the_time = |r: &Report| r.short.split_once('\n').unwrap().1.to_string(); // the first line has the time
    assert!(!without.findings.is_empty());
    let mut bad = String::from("[I 09:00:00.000] [kiln] Kiln 0.2.0-dev.21 starting (pid 300)\n\
        [W 09:00:00.100] [kiln] safe idle: build ab is not verified (x) and policy is verified-only; the game runs vanilla\n\
        [E 09:00:00.200] [kiln] clr: hostfxr failed to start\n\
        [I 09:00:00.300] [service:kiln-ui.dll] ui: swapchain 1280x800\n\
        [E 09:00:00.400] [service:kiln-world.dll] tracked writes: no slot; World.Write is off\n\
        [W 09:00:00.500] [service:kiln-world.dll] program 'a/b' refused: kiln.world holds 64 programs\n\
        [I 09:00:00.600] [kiln] net: chat-plus (0x81) joined with Kiln 0.2.0-dev.21: 6 mod(s), 13 shared channel(s)\n");
    for i in 0..60 {
        bad.push_str(&format!("[E 09:00:01.000] [mod:chat-plus] error {i}\n"));
    }
    let many: String = (0..=PLAYER_NAMES_MAX).map(|i| format!("[I 09:00:02.000] [kiln] net: Guest{i}x (0x81) joined with Kiln 0.2.0-dev.21\n")).collect();
    for log in [bad.clone(), format!("{bad}{many}")] {
        f.w("kiln/logs/kiln.prev.log", &log);
        let with = build(&f.input());
        assert!(file(&with, PREV).is_some());
        assert_eq!(with.findings, without.findings);
        assert_eq!(after_the_time(&with), after_the_time(&without));
        assert_eq!(file(&with, "game/kiln/logs/kiln.log"), file(&without, "game/kiln/logs/kiln.log"));
    }
    assert!(!file(&build(&f.input()), PREV).unwrap().contains("Guest"), "more names than the redactor takes: withheld");
}

#[test]
fn a_link_at_the_log_of_the_session_before_is_not_followed() {
    let f = Fx::healthy("prev-log-link");
    let target = f.root.join("elsewhere/private.txt");
    std::fs::create_dir_all(target.parent().unwrap()).unwrap();
    std::fs::write(&target, "[I 09:00:00.000] [kiln] Kiln 9.9.9 starting (pid 1)\nprivate text\n").unwrap();
    let link = f.game.join("kiln/logs/kiln.prev.log");
    #[cfg(unix)] std::os::unix::fs::symlink(&target, &link).unwrap();
    #[cfg(windows)] crate::util::test_junction(&link, target.parent().unwrap());
    let r = build(&f.input());
    assert!(file(&r, PREV).is_none() && prev_line(&r).is_none());
    assert!(!r.files.iter().any(|(_, b)| { let t = String::from_utf8_lossy(b); t.contains("private text") || t.contains("9.9.9") }));
    assert!(r.errors.iter().any(|e| e.starts_with(PREV) && e.contains("a link, not followed")), "{:?}", r.errors);
}

/// The budget: kiln.log and everything else of Kiln's own goes in first, so where it ends early kiln.prev.log is cut
/// before them; the small Kiln files of a full report stay whole beside it.
#[test]
fn budget_the_log_of_the_session_before_goes_after_kilns_other_logs() {
    let f = htr_sized("budget-prev-log", 900 << 10);
    f.w("kiln/logs/kiln.prev.log", format!("[I 09:00:00.000] [kiln] Kiln 0.2.0-dev.21 starting (pid 300)\n{}", log_lines("kiln", 3 << 19)));
    let r = build(&f.input());
    let prev = at(&r, PREV);
    for before in ["game/kiln/logs/kiln.log", "game/kiln/state/mods.json", "game/enshrouded.log", "launcher/launcher.log"] {
        assert!(at(&r, before) < prev, "{before} goes in first");
        assert!(!r.errors.iter().any(|e| e.starts_with(before)), "{before}: {:?}", r.errors);
    }
    let files: usize = r.files.iter().filter(|(n, _)| n != "summary.txt" && n != "report.json").map(|(_, b)| b.len()).sum();
    assert!(files <= TOTAL_MAX, "{files}");
}

/// A dedicated server's log is `logs/enshrouded_server.log`; its player lines are the game's own.
#[test]
fn a_servers_game_log_comes_from_its_logs_folder() {
    let f = Fx::healthy("game-log-server");
    f.rm("enshrouded.log");
    f.w("logs/enshrouded_server.log", "[I 00:01:25,021] [server] Player 'Thornwick' logged in with Permissions:\n\
        [I 00:02:00,000] [server] Remove Player 'Thornwick'\n[I 00:02:01,000] [online] Server connected from 198.51.100.4\n");
    let r = build(&f.input());
    assert!(file(&r, "game/enshrouded.log").is_none());
    let text = file(&r, "game/logs/enshrouded_server.log").expect("the server's log is in the zip");
    assert!(!text.contains("Thornwick") && !text.contains("198.51.100.4"), "{text}");
    assert!(text.contains("Player '<player>' logged in") && text.contains("Remove Player '<player>'"), "{text}");
    assert_eq!(file_kind("game/logs/enshrouded_server.log"), (FileGroup::Kiln, "game-log"));
}

/// ShroudForge's record of a pass that wrote three EML packs into the game data (report somamint-1206).
fn applied_pass(f: &Fx, target: &str, completed: u64, mods: serde_json::Value) {
    f.w("shroudforge/state.json", serde_json::json!({"schemaVersion": 1, "assets": {
        "schemaVersion": 1, "status": "applied", "phase": "startup", "target": target, "completedAt": completed,
        "fingerprint": "f", "mods": mods}}).to_string());
}

fn beastmaster() -> serde_json::Value {
    serde_json::json!([{"id": "emf_beastmaster_bear", "version": "3.0.0"}, {"id": "emf_beastmaster_beasts", "version": "2.3.0"},
        {"id": "emf_beastmaster_wilds", "version": "1.1.0"}])
}

const ALLOCATOR_LOG: &str = "[I 00:00:09,477] [game_server] Switching state from Initialize to Load after 187.45 ms\n\
    [I 00:00:09,525] [ecss] Programs: 816\n\
    [E 00:00:09,618] [ecss] Could not find component 6b1adfa8 when loading template Benchmark\n\
    [X 00:00:09,625] No allocator set in BaseDynamicArray\n";

/// 0.2.0-dev.33.17 (HTR 12-18): the same fatal when it does not come while the game sets up its game data never names
/// ShroudForge's startup mods, even with a pass on record: right after the world settings' Detailed Settings opened (a slider
/// of more than 32 steps), or anywhere else (a world, after its game data was set up).
#[test]
fn the_allocator_fatal_names_startup_mods_only_while_the_game_data_is_set_up() {
    let f = Fx::healthy("allocator-fatal-menu");
    applied_pass(&f, "enshrouded", 1_794_308_414, beastmaster());
    let none = |r: &Report| !r.findings.iter().any(|x| x.id == "allocator-fatal-startup-mods") && !r.summary.contains("emf_beastmaster");
    // HTR's log: the menu, no world loading
    f.w("enshrouded.log", "[I 00:00:53,441] [GameUi] Entered PreGame\n\
        [I 00:01:06,562] [GameUi] PreGame: Go to SessionStarter\n\
        [I 00:01:08,845] [GameUi] Open World Inspector Edit Pane\n\
        [I 00:01:10,747] [GameUi] Open Difficulty Detailed Settings\n\
        [X 00:01:10,747] No allocator set in BaseDynamicArray\n");
    let r = build(&f.input());
    assert!(none(&r), "{:#?}\n{}", r.findings, r.summary);
    assert!(r.summary.contains("right after the world settings' Detailed Settings opened: a settings slider with more than 32 steps"), "{}", r.summary);
    // a world that had finished loading its game data
    f.w("enshrouded.log", format!("{ALLOCATOR_LOG}[I 00:00:50,102] [game_server] Switching state from Load to LoadEcsScene after 42.99 s\n\
        [X 00:01:40,907] No allocator set in BaseDynamicArray\n").replacen("[X 00:00:09,625] No allocator set in BaseDynamicArray\n", "", 1));
    let r = build(&f.input());
    assert!(none(&r), "{:#?}\n{}", r.findings, r.summary);
    assert!(r.summary.contains("not while the game set up its game data, so ShroudForge's startup mods are not named"), "{}", r.summary);
    // a joined player's game: no game server state at all
    f.w("enshrouded.log", "[I 00:01:36,208] -------------- Session ----------------\n[X 00:01:40,907] No allocator set in BaseDynamicArray\n");
    assert!(none(&build(&f.input())));
    // the same pass with the fatal while the game data is set up: named (the_allocator_fatal_names_the_startup_mods_of_the_last_pass)
    f.w("enshrouded.log", ALLOCATOR_LOG);
    assert!(!none(&build(&f.input())));
}

/// K3: the game's "No allocator set in BaseDynamicArray" while ShroudForge's last startup pass had written startup mods
/// into the game data is a warning that names them and the test to run; never a finding without such a pass or without
/// the fatal.
#[test]
fn the_allocator_fatal_names_the_startup_mods_of_the_last_pass() {
    let f = Fx::healthy("allocator-fatal");
    f.w("enshrouded.log", ALLOCATOR_LOG);
    applied_pass(&f, "enshrouded", 1_794_308_414, beastmaster());
    let r = build(&f.input());
    let x = finding(&r, "allocator-fatal-startup-mods");
    assert_eq!(x.level, Level::Warning);
    for want in ["No allocator set in BaseDynamicArray", "emf_beastmaster_bear 3.0.0", "emf_beastmaster_beasts 2.3.0",
        "emf_beastmaster_wilds 1.1.0", "2026-11-10T11:00:14Z", "switch them off", "one at a time"] {
        assert!(x.text.contains(want), "{want}: {}", x.text);
    }
    // a pass that wrote no startup mod (all switched off: the clean data went back): a neutral line, no finding
    applied_pass(&f, "enshrouded", 1_794_308_414, serde_json::json!([]));
    let r = build(&f.input());
    assert!(!r.findings.iter().any(|x| x.id == "allocator-fatal-startup-mods"), "{:#?}", r.findings);
    assert!(r.summary.contains("No allocator set in BaseDynamicArray"), "{}", r.summary);
    // no record at all
    f.rm("shroudforge/state.json");
    let r = build(&f.input());
    assert!(!r.findings.iter().any(|x| x.id == "allocator-fatal-startup-mods"), "{:#?}", r.findings);
    assert!(r.summary.contains("No allocator set in BaseDynamicArray"), "{}", r.summary);
    // the packs, but the game did not stop with that fatal: nothing
    applied_pass(&f, "enshrouded", 1_794_308_414, beastmaster());
    f.w("enshrouded.log", "[I 00:00:09,700] [ecss] Initialized 4127 template infos\n");
    let r = build(&f.input());
    assert!(!r.findings.iter().any(|x| x.id == "allocator-fatal-startup-mods"), "{:#?}", r.findings);
    assert!(!r.summary.contains("No allocator set"), "{}", r.summary);
}

/// The game's data files written after the pass (a Steam update or file check, a reinstall): the record no longer says
/// what the game data holds, so the packs are not named.
#[test]
fn the_allocator_fatal_does_not_name_packs_the_game_data_no_longer_holds() {
    let f = Fx::healthy("allocator-fatal-newer-data");
    f.w("enshrouded.log", ALLOCATOR_LOG);
    f.w("enshrouded.kfc", b"kfc written now");
    applied_pass(&f, "enshrouded", 1_000_000_000, beastmaster());
    let r = build(&f.input());
    assert!(!r.findings.iter().any(|x| x.id == "allocator-fatal-startup-mods"), "{:#?}", r.findings);
    // the same data file, written before the pass ended: the packs are named
    applied_pass(&f, "enshrouded", crate::util::now_unix() as u64 + 60, beastmaster());
    assert!(build(&f.input()).findings.iter().any(|x| x.id == "allocator-fatal-startup-mods"));
}

/// A dedicated server: its own log, the record of the server's pass.
#[test]
fn the_allocator_fatal_on_a_server_reads_the_servers_log() {
    let f = Fx::healthy("allocator-fatal-server");
    f.rm("enshrouded.log");
    f.w("logs/enshrouded_server.log", ALLOCATOR_LOG);
    applied_pass(&f, "enshrouded_server", 1_794_308_414, beastmaster());
    let x = build(&f.input()).findings.into_iter().find(|x| x.id == "allocator-fatal-startup-mods").expect("finding");
    assert!(x.text.contains("emf_beastmaster_wilds 1.1.0") && x.text.contains("enshrouded_server.log"), "{}", x.text);
    // the client's pass does not explain the server's log
    applied_pass(&f, "enshrouded", 1_794_308_414, beastmaster());
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "allocator-fatal-startup-mods"));
}

#[test]
#[cfg(unix)]
fn review_k1k3_game_logs_refuse_directory_file_and_hard_links() {
    use std::os::unix::fs::symlink;
    let f = Fx::healthy("review-game-log-links");
    let outside = f.root.join("outside");
    std::fs::create_dir(&outside).unwrap();
    std::fs::write(outside.join("enshrouded_server.log"), "private-outside-marker\n").unwrap();
    symlink(&outside, f.game.join("logs")).unwrap();
    let r = build(&f.input());
    assert!(file(&r, "game/logs/enshrouded_server.log").is_none(), "a linked parent must not be read");
    assert!(r.errors.iter().any(|e| e.contains("game/logs/enshrouded_server.log") && e.contains("link")));
    f.rm("enshrouded.log");
    symlink(outside.join("enshrouded_server.log"), f.game.join("enshrouded.log")).unwrap();
    assert!(file(&build(&f.input()), "game/enshrouded.log").is_none());
    f.rm("enshrouded.log");
    std::fs::hard_link(outside.join("enshrouded_server.log"), f.game.join("enshrouded.log")).unwrap();
    assert!(file(&build(&f.input()), "game/enshrouded.log").is_none(), "hard links must not read an outside file either");
}

#[test]
fn review_k1k3_game_log_drops_a_cut_line_without_a_newline() {
    let f = Fx::healthy("review-game-log-cut");
    // The cut removes the field/prefix that identifies private text. No suffix of it is safe to publish.
    f.w("enshrouded.log", format!("[server] Player '{}PrivateSuffix' logged in", "x".repeat(GAME_LOG_MAX as usize + 100)));
    let r = build(&f.input());
    let text = file(&r, "game/enshrouded.log").unwrap();
    assert!(!text.contains("PrivateSuffix"), "cut player name escaped: {text}");
    assert!(text.starts_with("... (middle lines left out:"), "{text}");
}

#[test]
fn review_k1k3_game_log_special_names_and_non_utf8_are_private() {
    let f = Fx::healthy("review-game-log-special");
    let names = ["<MoonFox>", "A.*[B](C)+$^?", "O'Fern", "雪狐さん"];
    let mut bytes = vec![0xff, 0xfe, b'\r', b'\n'];
    for name in names {
        bytes.extend_from_slice(format!("[server] Player '{name}' logged in with Permissions:\r\nother: welcome {name}!\r\n").as_bytes());
    }
    bytes.extend_from_slice(b"path /var/home/frostling/x steamid:76561198000000001 ip 203.0.113.7\r\n");
    f.w("enshrouded.log", bytes);
    let r = build(&f.input());
    let text = file(&r, "game/enshrouded.log").unwrap();
    for name in names {
        assert!(!text.contains(name), "{name} escaped: {text}");
    }
    for gone in ["frostling", "76561198000000001", "203.0.113.7", "\r"] {
        assert!(!text.contains(gone));
    }
    assert!(text.contains('\u{fffd}') && text.contains("<player>"));
}

#[test]
fn review_k1k3_player_name_collection_has_a_count_limit() {
    let log: String = (0..10_000).map(|i| format!("[server] Player 'SyntheticPlayer{i}' logged in\n")).collect();
    assert!(player_names(&log).len() <= 256, "a 4 MiB log must not create thousands of redaction passes");
    let mut r = Redactor::default();
    for i in 0..1000 {
        r.add_players_from(&format!("[server] Player 'SyntheticPlayer{i}' logged in\n"));
    }
    assert!(r.words.len() <= 256, "the limit must hold across files too");
    assert_eq!(redact("welcome SyntheticPlayer999!", &r), "Contents withheld: player-name safety limit exceeded.");
    let f = Fx::healthy("review-game-log-overflow");
    f.w("enshrouded.log", format!("{log}other: welcome SyntheticPlayer9999!\n"));
    let report = build(&f.input());
    assert!(!file(&report, "game/enshrouded.log").unwrap().contains("SyntheticPlayer9999"));
}

#[test]
fn review_k1k3_allocator_requires_a_known_side_and_valid_pass_time() {
    let f = Fx::healthy("review-allocator-record");
    f.w("enshrouded.log", ALLOCATOR_LOG);
    for target in ["unknown", ""] {
        applied_pass(&f, target, crate::util::now_unix() as u64, beastmaster());
        assert!(crate::sf_startup::applied(&f.game).is_none(), "unknown target must not guess the client's side");
    }
    // a minute past the slack: `applied` reads the clock again later, and at `+ 121` a second ticking between the two
    // reads made the time no longer future (doctor-verify-3325: failed once on a PC run)
    for at in [u64::MAX, crate::util::now_unix() as u64 + crate::sf_startup::BOOT_SLACK + 60] {
        applied_pass(&f, "enshrouded", at, beastmaster());
        assert!(crate::sf_startup::applied(&f.game).is_none(), "invalid/future time must not bypass the data guard: {at}");
    }
    f.w("shroudforge/state.json", serde_json::json!({"assets": {"status": "applied", "target": "enshrouded", "mods": beastmaster()}}).to_string());
    assert!(crate::sf_startup::applied(&f.game).is_none(), "without completedAt the guard cannot run");
}

#[test]
fn review_k1k3_allocator_guard_checks_subseconds_and_both_data_files() {
    use std::time::{Duration, UNIX_EPOCH};
    let f = Fx::healthy("review-allocator-time");
    let completed = crate::util::now_unix() as u64 - 1000;
    for ext in ["kfc", "kfc_resources"] {
        let name = format!("enshrouded.{ext}");
        f.w(&name, "game data");
        let data = std::fs::File::options().write(true).open(f.game.join(&name)).unwrap();
        applied_pass(&f, "enshrouded", completed, beastmaster());
        data.set_modified(UNIX_EPOCH + Duration::from_secs(completed + 120)).unwrap();
        assert!(crate::sf_startup::applied(&f.game).is_some(), "exactly 120 seconds is allowed");
        data.set_modified(UNIX_EPOCH + Duration::from_secs(completed + 120) + Duration::from_millis(500)).unwrap();
        assert!(crate::sf_startup::applied(&f.game).is_none(), "more than 120 seconds, including subseconds, invalidates the pass");
        drop(data);
        f.rm(&name);
    }
}

#[test]
fn review_k1k3_allocator_does_not_name_a_later_pass_for_an_old_log() {
    use std::time::{Duration, UNIX_EPOCH};
    let f = Fx::healthy("review-allocator-old-log");
    f.w("enshrouded.log", ALLOCATOR_LOG);
    let completed = crate::util::now_unix() as u64 - 1000;
    applied_pass(&f, "enshrouded", completed, beastmaster());
    let log = std::fs::File::options().write(true).open(f.game.join("enshrouded.log")).unwrap();
    log.set_modified(UNIX_EPOCH + Duration::from_secs(completed - 121)).unwrap();
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "allocator-fatal-startup-mods"),
        "a fatal logged before these packs were applied must not name them");
    log.set_modified(UNIX_EPOCH + Duration::from_secs(completed - 120)).unwrap();
    assert!(build(&f.input()).findings.iter().any(|x| x.id == "allocator-fatal-startup-mods"), "allow bounded clock skew");
}

#[test]
fn review_k1k3_game_log_respects_the_last_bytes_of_report_budget() {
    let f = Fx::healthy("review-game-log-budget");
    let red = red(&f.root);
    let mut cx = Ctx { game: Some(&f.game), red: &red, exclude: &[], files: Vec::new(), left_out: Vec::new(),
        total: TOTAL_MAX - 8, errors: Vec::new(), findings: Vec::new() };
    let log = GameLog { name: GAME_LOGS[0], content: read_game_log(&f.game, GAME_LOGS[0]) };
    cx.add_game_log(&log);
    assert!(cx.total <= TOTAL_MAX, "the truncation note must fit too: {} > {TOTAL_MAX}", cx.total);
}

#[test]
fn review_k1k3_game_log_does_not_leak_short_common_or_overlong_names() {
    let f = Fx::healthy("review-game-log-name-length");
    for name in ["Al".to_string(), "Q".to_string(), "root".to_string(), "👻".to_string(), "LongPrivateName".repeat(8)] {
        f.w("enshrouded.log", format!("[server] Player '{name}' logged in\nother: welcome {name}!\n"));
        let r = build(&f.input());
        let text = file(&r, "game/enshrouded.log").unwrap();
        assert!(!text.contains(&format!("welcome {name}!")), "name escaped outside the player line: {text}");
    }
}

#[test]
fn review_k1k3_common_player_names_preserve_redaction_tokens() {
    let mut r = Redactor::default();
    r.add_players_from("[server] Player 'player' logged in\n[server] Player 'home' logged in\n");
    let tokens = "<home> <host> <player> <steamid>";
    assert_eq!(redact(tokens, &r), tokens);
    let once = redact("welcome player!", &r);
    assert_eq!(redact(&once, &r), once, "redaction stays idempotent for common player names too");
}

// ---------------------------------------------------------------- graphics: the game's startup lines, OptiScaler twice,
// upscaler leftovers (support-report-gfx; the Somamint DLSS case, report somamint-1207)

/// A client log of a Steam Deck whose GPU spoof did not reach the game: the startup graphics lines first (with the
/// lists of extensions and features the game prints between them), then a long session of other lines.
fn startup_log(session_lines: usize) -> String {
    let mut l = String::new();
    l.push_str("[I 00:00:00,010] [app] CommandLineParameters: /var/home/frostling/Games/Enshrouded/enshrouded.exe\n");
    l.push_str("[I 00:00:01,001] [graphics] Starting device enumeration...\n");
    l.push_str("[I 00:00:01,002] [graphics] Vulkan device 0 (AMD Custom GPU 0932 (RADV VANGOGH)):\n");
    l.push_str("[I 00:00:01,002] [graphics] - api version   : 1.3.296\n");
    l.push_str("[I 00:00:01,002] [graphics] - vendor id     : 0x00001002\n");
    l.push_str("[I 00:00:01,002] [graphics] - device type   : integrated\n");
    l.push_str("[I 00:00:01,003] [graphics] Finished device enumeration successfully\n");
    for n in 0..150 {
        l.push_str(&format!("[I 00:00:01,{:03}] [vulkan] Found vulkan device extension 'VK_EXT_fake_{n}'\n", 100 + n));
    }
    l.push_str("[I 00:00:01,300] [vulkan] VkPhysicalDeviceFeatures:\n");
    for n in 0..55 {
        l.push_str(&format!("[I 00:00:01,301] [vulkan] - feature{n}=true\n"));
    }
    l.push_str("[I 00:00:01,400] [graphics] selected device 0 (AMD Custom GPU 0932 (RADV VANGOGH)) for rendering!\n");
    l.push_str("[I 00:00:01,401] [graphics] Skipping DLSS on non-Nvidia GPU\n");
    for n in 0..12 {
        l.push_str(&format!("[I 00:00:01,402] [graphics] Vulkan Memory Type #{n}: heapIndex: 0, deviceLocal: 1\n"));
    }
    l.push_str("[I 00:00:01,410] [graphics] Vulkan Memory Heap #0: size: 1,073,741,824 deviceLocal: 1\n");
    l.push_str("[I 00:00:01,420] [graphics] Using existing vulkan pipeline cache path:/var/home/frostling/.cache/enshrouded size:1,024\n");
    l.push_str("[I 00:00:01,500] [graphics] Created Vulkan device!\n");
    l.push_str("[I 00:00:01,600] [renderer] a tag that only starts with render\n");
    l.push_str("[I 00:00:01,700] [server] Player 'Brambleheart' logged in with Permissions:\n");
    l.push_str("[I 00:00:02,000] [render] DLSS is not supported on this GPU!!\n");
    for n in 0..session_lines {
        l.push_str(&format!("[I 00:01:{:02},000] [app] play {n}\n", n % 60));
    }
    l
}

/// The game's startup graphics lines stay in their own summary file beside the full game log.
#[test]
fn the_game_logs_startup_graphics_lines_are_kept_beside_its_tail() {
    let f = Fx::healthy("gfx-startup");
    f.w("enshrouded.log", startup_log(3000));
    let r = build(&f.input());
    let full = file(&r, "game/enshrouded.log").expect("the full game log is in the zip");
    assert!(full.contains("Skipping DLSS") && full.contains("play 2999"), "normal ~120 KiB log stays whole");
    let text = file(&r, "game/enshrouded-startup-graphics.txt").expect("the startup lines are in the zip");
    assert!(text.starts_with("The game's startup graphics lines"), "labelled on the first line: {text}");
    for kept in ["Starting device enumeration", "Vulkan device 0 (AMD Custom GPU 0932 (RADV VANGOGH)):", "- vendor id     : 0x00001002",
        "- device type   : integrated", "Finished device enumeration successfully", "selected device 0", "Skipping DLSS on non-Nvidia GPU",
        "Vulkan Memory Heap #0", "Created Vulkan device!", "DLSS is not supported on this GPU!!"] {
        assert!(text.contains(kept), "{kept}: {text}");
    }
    // the lists the game prints between them, other tags, other lines of the log and other players
    for gone in ["Found vulkan device extension", "VkPhysicalDeviceFeatures", "- feature", "Memory Type #", "[renderer]", "[app]", "[server]",
        "Brambleheart", "play 0"] {
        assert!(!text.contains(gone), "{gone}: {text}");
    }
    // the same redaction as every file: the home folder in a path the game printed
    assert!(text.contains("pipeline cache path:<home>/.cache/enshrouded"), "{text}");
    assert!(!text.contains("frostling"), "{text}");
    // Kiln's group (support needs it, as the log's tail): not one the player leaves out
    assert_eq!(file_kind("game/enshrouded-startup-graphics.txt"), (FileGroup::Kiln, "game-graphics"));
    assert!(!excludable("game/enshrouded-startup-graphics.txt"));
    let c = contents(&r);
    let g = c.files.iter().find(|x| x.path == "game/enshrouded-startup-graphics.txt").unwrap();
    assert_eq!((g.group, g.about.as_str(), g.excludable), (FileGroup::Kiln, "game-graphics", false));
    assert!(g.replaced.contains_key("home"), "{:?}", g.replaced);
    assert!(r.summary.contains("game/enshrouded-startup-graphics.txt ("), "named under \"Files in this report\": {}", r.summary);
    assert!(r.errors.is_empty(), "{:?}", r.errors);
    // the player leaves nothing of it out by choosing "other mods"
    let mut input = f.input();
    input.exclude = vec![EXCLUDE_OTHER_MODS.to_string()];
    assert!(file(&build(&input), "game/enshrouded-startup-graphics.txt").is_some());
}

/// A runaway log larger than the 4 MiB scan window keeps both head and tail in game/enshrouded.log,
/// redacts player names that only appeared in the startup head (outside the 4 MiB tail scan), and still
/// populates game/enshrouded-startup-graphics.txt from the start of the file.
#[test]
fn the_startup_graphics_lines_of_a_log_larger_than_the_scan_window_are_read_from_its_start() {
    let f = Fx::healthy("gfx-startup-big");
    let mut log = startup_log(0);
    log.push_str("[I 00:00:02,100] [zone] Receive building zones (early startup)\n");
    log.push_str("[I 00:00:02,200] [server] Player 'EarlyHeadGuest' logged in with Permissions:\n");
    log.push_str("[I 00:00:02,300] [app] greeting EarlyHeadGuest from /var/home/frostling/saves\n");
    let filler = format!("[I 00:01:00,000] [app] {}\n", "x".repeat(100));
    log.push_str(&filler.repeat(GAME_LOG_SCAN_MAX as usize / filler.len() + 1000));
    assert!(log.len() as u64 > GAME_LOG_SCAN_MAX + 64 * 1024, "the start is out of the scan window: {}", log.len());
    log.push_str("[I 00:08:59,000] [server] Player 'LateTailGuest' logged in with Permissions:\n");
    log.push_str("[I 00:08:59,500] [app] goodbye LateTailGuest from 203.0.113.9\n");
    log.push_str("[I 00:09:00,000] [graphics] a line at the very end\n");
    f.w("enshrouded.log", &log);
    let r = build(&f.input());
    let capped = file(&r, "game/enshrouded.log").unwrap();
    assert!(capped.len() as u64 <= GAME_LOG_MAX + 256, "{}", capped.len());
    assert!(capped.contains("Skipping DLSS on non-Nvidia GPU") && capped.contains("Receive building zones (early startup)"),
        "head preserved in capped runaway log");
    assert!(capped.contains("... (middle lines left out:"), "middle omission marker present");
    assert!(capped.contains("a line at the very end"), "tail preserved in capped runaway log");
    for gone in ["EarlyHeadGuest", "LateTailGuest", "frostling", "203.0.113.9"] {
        assert!(!capped.contains(gone), "{gone} leaked in capped runaway log");
    }
    assert!(capped.contains("greeting <player> from <home>/saves"), "head player name redacted outside login line too");
    assert!(capped.contains("goodbye <player> from <ip>"), "tail player name and IP redacted");
    let text = file(&r, "game/enshrouded-startup-graphics.txt").expect("read from the start of the file");
    assert!(text.contains("Skipping DLSS on non-Nvidia GPU") && text.contains("- vendor id     : 0x00001002"), "{text}");
    assert!(!text.contains("a line at the very end"), "only the start of the log: {text}");
    assert!(text.len() <= STARTUP_GRAPHICS_MAX + 1000, "{}", text.len());
}

/// A head is bounded in lines, bytes and the part of the log it reads; lines of the log's other tags never get in.
#[test]
fn the_startup_graphics_lines_are_bounded_and_only_graphics_tags() {
    let f = Fx::healthy("gfx-startup-bounds");
    // many graphics lines: the first STARTUP_GRAPHICS_LINES, a note says how many were over
    let many: String = (0..500).map(|n| format!("[I 00:00:01,000] [graphics] check {n}\n")).collect();
    f.w("enshrouded.log", &many);
    let text = file(&build(&f.input()), "game/enshrouded-startup-graphics.txt").unwrap().to_string();
    let body: Vec<&str> = text.lines().skip(1).collect();
    assert_eq!(body.len(), STARTUP_GRAPHICS_LINES, "{text}");
    assert!(body[0].ends_with("check 0") && body[STARTUP_GRAPHICS_LINES - 1].ends_with(&format!("check {}", STARTUP_GRAPHICS_LINES - 1)), "{text}");
    assert!(text.lines().next().unwrap().contains("420 more"), "{}", text.lines().next().unwrap());
    // upscaler lines past the limit are kept, a few of them
    let mut upscaler = many.clone();
    for n in 0..50 {
        upscaler.push_str(&format!("[I 00:00:02,000] [render] DLSS verdict {n}\n"));
    }
    f.w("enshrouded.log", &upscaler);
    let text = file(&build(&f.input()), "game/enshrouded-startup-graphics.txt").unwrap().to_string();
    assert_eq!(text.lines().skip(1).count(), STARTUP_GRAPHICS_LINES + STARTUP_GRAPHICS_UPSCALER_EXTRA, "{text}");
    assert!(text.contains("DLSS verdict 0") && text.contains(&format!("DLSS verdict {}", STARTUP_GRAPHICS_UPSCALER_EXTRA - 1))
        && !text.contains(&format!("DLSS verdict {STARTUP_GRAPHICS_UPSCALER_EXTRA}")), "{text}");
    // long lines: the byte bound decides, and no line is cut in the middle
    let long: String = (0..200).map(|n| format!("[I 00:00:01,000] [vulkan] {n:03} {}\n", "x".repeat(300))).collect();
    f.w("enshrouded.log", &long);
    let text = file(&build(&f.input()), "game/enshrouded-startup-graphics.txt").unwrap().to_string();
    assert!(text.len() <= STARTUP_GRAPHICS_MAX + 1000, "{}", text.len());
    assert!(text.lines().skip(1).all(|l| l.ends_with(&"x".repeat(300))), "whole lines only");
    // a line far longer than a log line ever is: left out whole, never cut
    f.w("enshrouded.log", format!("[I 00:00:01,000] [graphics] {}\n[I 00:00:01,001] [graphics] short\n", "y".repeat(5000)));
    let text = file(&build(&f.input()), "game/enshrouded-startup-graphics.txt").unwrap().to_string();
    assert!(text.contains("] [graphics] short") && !text.contains("yyyy"), "{text}");
    // the start of the log is what is read: a graphics line after the first HEAD_MAX bytes is not in it
    let filler = format!("[I 00:00:01,000] [app] {}\n", "z".repeat(100));
    f.w("enshrouded.log", format!("{}[I 00:03:00,000] [graphics] Skipping DLSS on non-Nvidia GPU\n", filler.repeat(GAME_LOG_HEAD_MAX as usize / filler.len() + 100)));
    let r = build(&f.input());
    assert!(file(&r, "game/enshrouded-startup-graphics.txt").is_none(), "no graphics lines in the head: no file");
    // none at all, or a log without graphics tags: nothing added, as before
    f.w("enshrouded.log", "[I 00:00:00,001] [app] hello\n[I 00:00:00,002] [renderer] isReadyForRendering = true\n");
    let r = build(&f.input());
    assert!(file(&r, "game/enshrouded-startup-graphics.txt").is_none());
    assert_eq!(file(&r, "game/enshrouded.log"), Some("[I 00:00:00,001] [app] hello\n[I 00:00:00,002] [renderer] isReadyForRendering = true\n"));
    // a line whose tag comes first (no level or time before it) is a graphics line too; an unfinished last line is not
    f.w("enshrouded.log", "[graphics] first form\n[vulkan] second form\n[I 00:00:00,003] [graphics] unfinished");
    let text = file(&build(&f.input()), "game/enshrouded-startup-graphics.txt").unwrap().to_string();
    assert!(text.contains("[graphics] first form\n[vulkan] second form\n") && !text.contains("unfinished"), "{text}");
}

/// A dedicated server draws nothing: its log has no startup graphics file, and the budget of the zip still holds.
#[test]
fn a_servers_log_has_no_startup_graphics_file_and_the_size_limit_holds() {
    let f = Fx::healthy("gfx-startup-server");
    f.rm("enshrouded.log");
    f.w("logs/enshrouded_server.log", "[I 00:00:00,001] [graphics] Starting device enumeration...\n");
    let r = build(&f.input());
    assert!(r.files.iter().all(|(n, _)| !n.contains("startup-graphics")), "{:?}", r.files.iter().map(|x| &x.0).collect::<Vec<_>>());
    // the file counts against TOTAL_MAX like every file: with no room left it is cut and says so
    let red = red(&f.root);
    let mut cx = Ctx { game: Some(&f.game), red: &red, exclude: &[], files: Vec::new(), left_out: Vec::new(),
        total: TOTAL_MAX - 8, errors: Vec::new(), findings: Vec::new() };
    f.w("enshrouded.log", startup_log(0));
    let log = GameLog { name: GAME_LOGS[0], content: read_game_log(&f.game, GAME_LOGS[0]) };
    cx.add_game_log(&log);
    cx.add_startup_graphics(&log);
    assert!(cx.total <= TOTAL_MAX, "{} > {TOTAL_MAX}", cx.total);
}

/// OptiScaler under more than one name is one finding that names each file; one copy, its ini alone and other DLLs under
/// its names are none.
#[test]
fn optiscaler_installed_twice_is_a_warning_naming_each_file() {
    let f = Fx::healthy("gfx-optiscaler-twice");
    let dll = |exports: &[&str]| crate::pe::build_test_dll(exports, b"OptiScaler.ini");
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=auto\n");
    f.w("dxgi.dll", dll(&["CreateDXGIFactory"]));
    let r = build(&f.input());
    assert!(r.findings.iter().any(|x| x.id == "optiscaler") && !r.findings.iter().any(|x| x.id == "optiscaler-twice"), "{:#?}", r.findings);
    // another DLL under another of its names that is not OptiScaler: still one
    f.w("version.dll", crate::pe::build_test_dll(&["GetFileVersionInfoW"], b"a mod's own proxy"));
    assert!(!build(&f.input()).findings.iter().any(|x| x.id == "optiscaler-twice"));
    // both are OptiScaler
    f.w("version.dll", dll(&["GetFileVersionInfoW"]));
    let r = build(&f.input());
    let x = finding(&r, "optiscaler-twice");
    assert_eq!(x.level, Level::Warning);
    assert!(x.text.contains("more than once") && x.text.contains("dxgi.dll") && x.text.contains("version.dll"), "{}", x.text);
    assert!(ids(&r).contains(&"optiscaler-twice"), "a warning, not a note: {:?}", ids(&r));
    assert!(r.summary.contains("[warning] OptiScaler is installed more than once"), "{}", r.summary);
    assert!(r.short.contains("more than once"), "the short summary lists warnings: {}", r.short);
    // the one-copy finding is still there, once
    assert_eq!(r.findings.iter().filter(|x| x.id == "optiscaler").count(), 1);
    // three copies, one of them OptiScaler's .asi build: each named, in name order
    f.w("OptiScaler.asi", dll(&["x"]));
    let r = build(&f.input());
    let x = finding(&r, "optiscaler-twice");
    let (a, b, c) = (x.text.find("OptiScaler.asi"), x.text.find("dxgi.dll"), x.text.find("version.dll"));
    assert!(a.is_some() && a < b && b < c, "{}", x.text);
    // only file names: no path, nothing of the game folder's place
    assert!(!x.text.contains(&f.game.to_string_lossy().to_string()) && !x.text.contains('/') && !x.text.contains('\\'), "{}", x.text);
    // report.json carries it for the public post too
    let json: serde_json::Value = serde_json::from_str(file(&r, "report.json").unwrap()).unwrap();
    assert!(json["findings"].as_array().unwrap().iter().any(|x| x["id"] == "optiscaler-twice" && x["level"] == "warning"));
}

/// The files of the game folder that matter for upscalers are listed, by name, size and time, never by content.
#[test]
fn upscaler_leftovers_are_listed_by_name_size_and_time_never_content() {
    use std::time::{Duration, UNIX_EPOCH};
    let f = Fx::healthy("gfx-leftovers");
    // the indented lines under the "Upscaler files in the game folder" header, in "Kiln in the game"
    let block = |r: &Report| -> Vec<String> {
        let s = &r.summary;
        let from = s.find("== Kiln in the game ==").unwrap();
        let section = &s[from..from + s[from..].find("== Profile ==").unwrap()];
        let at = section.find("Upscaler files in the game folder").unwrap_or_else(|| panic!("{section}"));
        section[at..].lines().skip(1).take_while(|l| l.starts_with("  ")).map(str::to_string).collect()
    };
    // nothing of it: said so
    let r = build(&f.input());
    assert!(r.summary.contains("Upscaler files: none found"), "{}", r.summary);
    assert!(!r.summary.contains("Upscaler files in the game folder"), "{}", r.summary);
    // 2026-10-19 12:00:00 UTC
    let when = UNIX_EPOCH + Duration::from_secs(1_792_411_200);
    let put = |name: &str, bytes: &[u8]| {
        f.w(name, bytes);
        std::fs::File::options().write(true).open(f.game.join(name)).unwrap().set_modified(when).unwrap();
    };
    put("nvapi64.dll", &[1u8; 1234]);
    put("nvapi64.dll.b", b"SECRET-CONTENT-IN-A-BACKUP");
    put("fakenvapi.dll", &[2u8; 77]);
    put("fakenvapi.ini", b"[fakenvapi]\nforce_latencyflex=0\n");
    put("nvngx.dll", &[3u8; 4096]);
    put("_nvngx.dll", &[3u8; 10]);
    put("amd_fidelityfx_vk.dll.b", &[4u8; 5]);
    put("Version.ORIG.dll", &[5u8; 6]);
    put("frostling-backup.dll.b", &[6u8; 7]);
    // (0.2.0-dev.33.1) the names Kiln's upscaler steps aside for are listed too, the game's own libxess.dll included: the
    // report shows what made it step aside (KR Deck report 2026-12-13: "none found" with libxess.dll next to the game)
    put("amd_fidelityfx_vk.dll", &[7u8; 8]);
    put("LibXeSS.dll", &[8u8; 9]);
    put("dlsstweaks.ini", b"[DLSS]\n");
    // the game's own DLSS DLL, other DLLs and look-alikes are not leftovers
    put("nvngx_dlss.dll", &[7u8; 8]);
    put("libxess.dll.bak", b"x");
    put("dxgi.dll", &crate::pe::build_test_dll(&["CreateDXGIFactory"], b"ReShade 6.4"));
    put("notes.b", b"x");
    put("version.dll.bak", b"x");
    std::fs::create_dir_all(f.game.join("folder.dll.b")).unwrap();
    let r = build(&f.input());
    let lines = block(&r);
    let line = |name: &str| lines.iter().find(|l| l.ends_with(&format!("  {name}"))).unwrap_or_else(|| panic!("{name}: {lines:#?}")).clone();
    for (name, size) in [("nvapi64.dll", 1234), ("nvapi64.dll.b", 26), ("fakenvapi.dll", 77), ("fakenvapi.ini", 32), ("nvngx.dll", 4096), ("_nvngx.dll", 10),
        ("amd_fidelityfx_vk.dll.b", 5), ("Version.ORIG.dll", 6), ("amd_fidelityfx_vk.dll", 8), ("LibXeSS.dll", 9), ("dlsstweaks.ini", 7)] {
        let l = line(name);
        assert!(l.contains(&format!(" {size}  ")) && l.contains("2026-10-19 12:00:00Z"), "{l}");
    }
    assert!(line("<user>-backup.dll.b").contains(" 7  "), "the user name is replaced in a file name: {lines:#?}");
    assert_eq!(lines.len(), 12, "{lines:#?}");
    assert!(!r.summary.contains("frostling"), "{}", r.summary);
    // names, sizes and dates only: no content anywhere, no file of its own in the zip
    assert!(!r.files.iter().any(|(_, b)| String::from_utf8_lossy(b).contains("SECRET-CONTENT") || String::from_utf8_lossy(b).contains("force_latencyflex")));
    assert!(!r.files.iter().any(|(n, _)| n.starts_with("game/nvapi") || n.starts_with("game/fakenvapi") || n.starts_with("game/nvngx")));
    assert!(r.errors.is_empty(), "{:?}", r.errors);
    // a long list is cut, and says how many
    for n in 0..60 {
        put(&format!("backup-{n:02}.dll.b"), b"x");
    }
    let lines = block(&build(&f.input()));
    assert_eq!(lines.len(), UPSCALER_FILES_MAX + 1, "{lines:#?}");
    assert!(lines.last().unwrap().contains("and 32 more"), "{lines:#?}");
    // a dedicated server draws nothing: nothing of it in its report
    let mut server = f.input();
    server.install.as_mut().unwrap().kind = GameKind::Server;
    assert!(!build(&server).summary.contains("Upscaler files"));
}

// ---------------------------------------------------------------- the relay's zip check on a real report

/// A log with the numbers real ones carry, so it compresses about 4 to 1 as they do.
#[cfg(feature = "zip")]
fn busy_log(tag: &str, lines: usize) -> String {
    let mut x = 0x9e37_79b9u32;
    (0..lines).map(|n| {
        x = x.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
        format!("[I 12:{:02}:{:02},{:03}] [{tag}] step {n} took {} us, handle {x:08x}\n", n / 60 % 60, n % 60, n % 1000, x % 9000)
    }).collect()
}

/// Kinds of file `file_kind` names that the fixture below does not make, each with its reason.
#[cfg(feature = "zip")]
const NOT_IN_THE_RELAY_FIXTURE: [(&str, &str); 2] = [
    ("kiln-other", "a fallback of file_kind: no collector writes another file under kiln/logs/ today"),
    ("listing", "a fallback of file_kind: only the three named listings are written"),
];

/// 12-06..12-07: the relay refused every launcher report, because reports had gained mod-data/ logs, `.log.old`,
/// `kiln/state/overlay-start.guard` and logs that compress far (XHL-Core's host log, 142 to 1), and the relay's zip check
/// (kilnbot, relay/zipcheck.mjs) knew none of them; players read "frostdev.io isn't answering". This builds a report with
/// the launcher's own builder from an install holding every kind of file a report carries today, zips it as "Send to Kiln
/// support" does ([`zip_bytes`]) and runs that check on it with node.
///
/// `KILNBOT_DIR` is the kilnbot checkout (the folder holding relay/zipcheck.mjs). Without it the test says so and passes;
/// tools/check.sh's optional `relay` stage runs it when it is set, and a release check should set it. A report that gains a new kind of file
/// adds one to this fixture: the last assertion names the kinds `file_kind` knows that the fixture lacks.
#[cfg(feature = "zip")]
#[test]
fn a_real_report_passes_the_relays_zip_check() {
    let Some(kilnbot) = std::env::var_os("KILNBOT_DIR").filter(|d| !d.is_empty()) else {
        eprintln!("relay zipcheck: SKIPPED, KILNBOT_DIR is not set (the kilnbot checkout: the test runs its relay/zipcheck.mjs on a real report's zip)");
        return;
    };
    let check = Path::new(&kilnbot).join("relay").join("zipcheck.mjs");
    assert!(check.is_file(), "KILNBOT_DIR={kilnbot:?} has no relay/zipcheck.mjs");

    let f = Fx::healthy("relay-zipcheck");
    let mod_entry = |id: &str| serde_json::json!({"id": id, "version": "1.0.0", "path": "p", "enabled": true});
    f.profile(serde_json::json!(false), serde_json::json!({"kiln": [mod_entry("chat-plus"), mod_entry("kiln-auto-loot")]}));
    // the mods' own logs (mod-data/), with the rotated one (.log.old)
    f.w("kiln/data/kiln-auto-loot/kiln-auto-loot.log", busy_log("auto-loot", 1500));
    f.w("kiln/data/kiln-auto-loot/kiln-auto-loot.log.old", busy_log("auto-loot", 800));
    // Kiln's overlay start guard (.guard), the logs and state beside it
    f.w("kiln/state/overlay-start.guard", "5 1 3 3 1 0 0.2.0-dev.32.27 w2-1f2e\n");
    // Include a completed repair so the relay sees the Doctor history produced by the report builder.
    f.w(crate::doctor::HISTORY, serde_json::json!({"format": 1, "records": [{
        "id": "fixture-repair", "action": "chain-off", "finding": "chain-missing",
        "at": "2026-12-10T10:00:00Z", "by": "launcher", "state": "done",
        "summary": "Switched off a missing chain entry."
    }]}).to_string());
    f.w("kiln/logs/kiln.log", format!("{}{}", std::fs::read_to_string(f.game.join("kiln/logs/kiln.log")).unwrap(), busy_log("kiln", 3000)));
    f.w("kiln/logs/eml.log", busy_log("eml", 300));
    f.w("shroudforge/logs/shroudforge-client.log", "[INFO] ShroudForge bootstrap 1.8.2 starting\n");
    f.w("kiln/logs/tick-stats.jsonl", (0..200).map(|n| format!("{{\"world\":\"w1\",\"minute\":{n},\"preUs\":{},\"postUs\":{}}}\n", n * 7 % 90, n * 13 % 120)).collect::<String>());
    f.w("kiln/logs/greeneye-loader.log", "[10:00:00.000] kiln-greeneye 1.0.0 (GreeneyeHost API 2) on the client\n");
    f.w("kiln/crash-reports/crash-20261206T230500Z.txt", "Kiln crash report\nthread 'tick' panicked\n");
    f.w("kiln/chain.ini", "[Chain]\nnext=none\n");
    f.w("kiln/kiln.json", br#"{"format":1}"#);
    // the game's own log: the GPU lines at its start (the startup graphics file), then a long session
    f.w("enshrouded.log", startup_log(3000));
    // XHL-Core's plugin host log: one line over and over, about 140 to 1
    let xhl: String = (0..3800).map(|n| format!("[XHL-Native-Host] plugin tick {}: BuildingTools ok\n", n % 80)).collect();
    f.w("XHL-Native-Plugin-Host.log", &xhl);
    f.w("kiln/chain/xhl-core/xhl-core.dll", b"MZ");
    f.w("kiln/chain/xhl-core/XHL-Native-Plugin-Host.log", &xhl);
    // other mods' logs in the game folder, OptiScaler's ini and log (a graphics tool beside the game)
    for log in ["BuildingTools.log", "BuildingTools.prev.log", "shroudlink.log", "shroudlink_client.log", "auto-loot-plus.log", "AdvancedTerrainEdit/AdvancedTerrainEdit.log", "OptiScaler.log"] {
        f.w(log, busy_log("mod", 200));
    }
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=auto\n");
    f.w("winmm.dll", crate::pe::build_test_dll(&["timeGetTime"], b"OptiScaler.ini"));
    // a Greeneye mod's logs and status file (greeneye-mods/), the launcher's own log (launcher/)
    f.w("greeneye/unlock-map-markers/mod.json", br#"{"id":"unlock-map-markers"}"#);
    f.w("greeneye/unlock-map-markers/unlock_map_markers.log", busy_log("greeneye", 100));
    f.w("greeneye/unlock-map-markers/UnlockMapMarkers.status", "running\n");
    f.w("greeneye/loader.log", "Greeneye Loader 1.2.2\n");
    f.w("kiln/state/greeneye.json", serde_json::to_vec(&serde_json::json!({"format": 1, "plugin": "kiln-greeneye", "status": "running", "steppedAside": false, "pid": 412,
        "mods": [{"id": "unlock-map-markers", "status": "started", "folder": f.game.join("greeneye/unlock-map-markers").display().to_string()}]})).unwrap());
    std::fs::create_dir_all(f.root.join("data/logs")).unwrap();
    std::fs::write(f.root.join("data/logs/launcher.log"), busy_log("launcher", 400)).unwrap();

    // a custom folder started directly (Proton): the launcher's game-start.log (launcher/)
    let mut input = f.input();
    input.tool = "kiln-launcher 0.2.0-dev.32.27".into();
    let mut inst = f.install(Platform::Proton);
    inst.source = "manual".into();
    input.install = Some(inst.clone());
    let dirs = input.dirs.clone().unwrap();
    std::fs::create_dir_all(dirs.logs()).unwrap();
    std::fs::write(crate::launch::direct_log(&dirs, &inst), busy_log("wine", 300)).unwrap();
    let r = build(&input);
    assert!(r.errors.is_empty(), "{:?}", r.errors);
    let zip = zip_bytes(&r).unwrap();

    // the fixture holds what the old relay refused: each of the five folders, .log.old, .guard, a log over the old limit of 50 to 1
    let names: Vec<&str> = r.files.iter().map(|(n, _)| n.as_str()).collect();
    for needed in ["mod-data/kiln-auto-loot/kiln-auto-loot.log", "mod-data/kiln-auto-loot/kiln-auto-loot.log.old", "game/kiln/state/overlay-start.guard",
        "game/enshrouded-startup-graphics.txt", "game/XHL-Native-Plugin-Host.log", "greeneye-mods/unlock-map-markers/game/UnlockMapMarkers.status",
        "launcher/launcher.log", "listings/game-folder.txt", "game/kiln/doctor/history.json", SF_CLIENT_LOG_FILE] {
        assert!(names.contains(&needed), "{needed} is not in the report: {names:?}");
    }
    let mut a = zip::ZipArchive::new(std::io::Cursor::new(&zip)).unwrap();
    let x = a.by_name("game/XHL-Native-Plugin-Host.log").unwrap();
    let ratio = x.size() / x.compressed_size().max(1);
    assert!((70..1000).contains(&ratio), "XHL-Core's log should compress 70 to 1000 to 1 here, not {ratio} to 1");
    drop(x);

    // every kind of file `file_kind` names is in this report
    let src = include_str!("report.rs");
    let named: std::collections::BTreeSet<&str> = {
        let body = &src[src.find("pub fn file_kind").unwrap()..src.find("pub fn excludable").unwrap()];
        let mut kinds = std::collections::BTreeSet::new();
        // every group: a new FileGroup does not build until it is named here, so its kinds can't go unseen
        let groups = [FileGroup::Kiln, FileGroup::Settings, FileGroup::Listings, FileGroup::Mods].map(|g| match g {
            FileGroup::Kiln | FileGroup::Settings | FileGroup::Listings | FileGroup::Mods => format!("{g:?}"),
        });
        for group in groups {
            for part in body.split(&format!("({group}, \"")).skip(1) {
                kinds.insert(part.split('"').next().unwrap());
            }
        }
        kinds
    };
    let present: std::collections::BTreeSet<&str> = names.iter().map(|n| file_kind(n).1).collect();
    let missing: Vec<&&str> = named.difference(&present).filter(|k| !NOT_IN_THE_RELAY_FIXTURE.iter().any(|(n, _)| n == *k)).collect();
    assert!(missing.is_empty(), "add a file of each of these kinds to the fixture of this test (or to NOT_IN_THE_RELAY_FIXTURE with the reason): {missing:?}");

    // the relay's own check, in node, on that zip
    const RUN: &str = r#"import fs from 'node:fs';
import { pathToFileURL } from 'node:url';
const [, check, zip] = process.argv;
const { checkReportZip, ZipProblem } = await import(pathToFileURL(check).href);
try {
  const z = checkReportZip(fs.readFileSync(zip));
  console.log(`relay zipcheck: ok (${z.files.length} files, ${z.size} bytes, ${z.uncompressed} unpacked)`);
} catch (e) {
  if (!(e instanceof ZipProblem)) throw e;
  console.log(`relay zipcheck: REFUSED: ${e.problem}`);
  process.exit(1);
}"#;
    let path = f.root.join("report.zip");
    std::fs::write(&path, &zip).unwrap();
    // only node and the named checkout's file: no preloads or module paths from the environment
    let out = std::process::Command::new("node").env_remove("NODE_OPTIONS").env_remove("NODE_PATH")
        .args(["--input-type=module", "-e", RUN]).arg(&check).arg(&path).output()
        .expect("node runs the relay's zip check (KILNBOT_DIR is set, so node is needed)");
    let said = format!("{}{}", String::from_utf8_lossy(&out.stdout), String::from_utf8_lossy(&out.stderr));
    eprint!("{said}");
    assert!(out.status.success() && said.contains("relay zipcheck: ok"),
        "the relay would refuse a report this launcher builds (players would read \"frostdev.io isn't answering\"): change the relay's zip check, or the report, before releasing: {said}");
}

#[test]
fn clr_failure_emits_problem_and_marks_mods_json_stale() {
    let f = Fx::healthy("clr-fail-stale");
    f.w("kiln/state/mods.json", br#"{"format":1,"pid":412,"written":"2026-11-10T11:00:01Z","generation":3,"mods":[{"id":"stale-failed-mod","version":"1.0.0","state":"failed","reason":"stale reason"},{"id":"stale-hosted-mod","version":"1.0.0","state":"skipped","reason":"starts when you host a world (single-player or co-op)"}]}"#);
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.32", "pid": 900, "written": "2026-12-07T18:00:01Z",
        "bootStarted": "2026-12-07T18:00:00.500Z", "bootId": "cur00000000000000000000000000001",
        "side": "client", "exe": {"name": "enshrouded.exe", "verified": true}, "policy": "verified-only", "hooks": true,
        "clr": {"started": false, "error": "the .NET host did not start (kiln.log, [clr] lines)"},
        "profile": {"mode": "active", "id": "my-mods", "generation": 3},
        "paths": {"game": r"Z:\var\home\frostling\Enshrouded"}, "chain": [], "plugins": [], "errors": [],
    })).unwrap());
    f.w("kiln/logs/kiln.log",
        "[I 18:00:00.000] [kiln] Kiln 0.2.0-dev starting (pid 900)\n\
         [I 18:00:00.050] [kiln] side: client\n\
         [W 18:00:00.100] [kiln] clr: load_assembly(Kiln.Host.dll) failed (0x8007013d); trying the isolated loader\n\
         [E 18:00:00.200] [kiln] clr: loading Kiln.Host.Entry.Init failed (0x8007013d)\n");
    let r = build(&f.input());
    let c = finding(&r, "clr-failed");
    assert_eq!(c.level, Level::Problem);
    assert!(c.text.contains("0x8007013d") && c.text.contains(".NET"), "{}", c.text);
    assert!(r.summary.contains("mods.json") && r.summary.contains("stale"), "{}", r.summary);
    assert!(!r.summary.contains("stale-failed-mod"), "stale mods must not be printed as loaded: {}", r.summary);
    assert!(!r.findings.iter().any(|x| x.id == "mod-failed" || x.id == "hosted-mods"), "{:#?}", r.findings);
}

#[test]
fn full_world_program_slots_and_no_world_write_are_told() {
    let f = Fx::healthy("world-slots");
    let head = "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\n[I 11:00:00.100] [kiln] boot complete; handing control to the game\n";
    let refused = |n: usize| (0..n).map(|i| format!("[E 11:00:01.000] [service:kiln-world.dll] program 'prog_{i}' refused: kiln.world holds 64 programs at most (all of Kiln's services and mods together)\n")).collect::<String>();
    f.w("kiln/logs/kiln.log", format!("{head}{}[E 11:00:09.000] [service:kiln-world.dll] tracked writes: program kiln_world_writes could not be made; World.Write is off\n", refused(10)));
    let r = build(&f.input());
    let off = finding(&r, "world-writes-off");
    assert_eq!(off.level, Level::Problem);
    assert!(off.text.contains("World.Write was off") && off.text.contains("kiln_world_writes could not be made"), "{}", off.text);
    assert!(off.text.ends_with("If the world program slots were full too, update Kiln and your mods: a newer Kiln keeps a slot for this program."), "{}", off.text);
    let full = finding(&r, "world-programs-full");
    assert_eq!(full.level, Level::Warning);
    assert!(full.text.contains("prog_0, prog_1") && full.text.contains("prog_7 and 2 more.") && !full.text.contains("prog_8"), "{}", full.text);
    assert!(full.text.contains("these world programs did not start") && full.text.contains("the mods that use them"), "{}", full.text);
    assert!(r.summary.contains("World.Write was off"), "{}", r.summary);
    // a world loaded without a mod loses what the mod added: no text sends a player there
    for text in [&off.text, &full.text] {
        let low = text.to_lowercase();
        assert!(!["switch off", "turn off", "take out", "remove", "uninstall", "disable"].iter().any(|w| low.contains(w)), "{text}");
    }

    // one program too many and Kiln's own there: the warning alone
    f.w("kiln/logs/kiln.log", format!("{head}{}", refused(1)));
    let r = build(&f.input());
    assert!(finding(&r, "world-programs-full").text.contains("did not start: prog_0. Parts"));
    assert!(!r.findings.iter().any(|x| x.id == "world-writes-off"), "{:#?}", r.findings);
}

#[test]
fn mods_json_mismatched_boot_id_and_legacy_timestamps_detect_staleness() {
    let f = Fx::healthy("mods-bootid-stale");
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.32", "pid": 412, "written": "2026-11-10T11:00:01Z",
        "bootStarted": "2026-11-10T11:00:00.200Z", "bootId": "bootnew0000000000000000000000001",
        "side": "client", "exe": {"name": "enshrouded.exe", "verified": true}, "policy": "verified-only", "hooks": true,
        "clr": {"started": true, "error": serde_json::Value::Null},
        "profile": {"mode": "active", "id": "my-mods", "generation": 3},
        "paths": {"game": r"Z:\var\home\frostling\Enshrouded"}, "chain": [], "plugins": [], "errors": [],
    })).unwrap());
    // Same pid and same second, but older bootId -> stale!
    f.w("kiln/state/mods.json", br#"{"format":1,"pid":412,"written":"2026-11-10T11:00:01Z","generation":3,"bootId":"bootold0000000000000000000000000","mods":[{"id":"old-mod","version":"1.0.0","state":"failed","reason":"boom"}]}"#);
    let r = build(&f.input());
    assert!(r.summary.contains("stale"), "{}", r.summary);
    assert!(!r.summary.contains("old-mod"), "{}", r.summary);
    assert!(!r.findings.iter().any(|x| x.id == "mod-failed"), "{:#?}", r.findings);

    // Matching bootId -> current!
    f.w("kiln/state/mods.json", br#"{"format":1,"pid":412,"written":"2026-11-10T11:00:01Z","generation":3,"bootId":"bootnew0000000000000000000000001","mods":[{"id":"current-mod","version":"1.0.0","state":"loaded"}]}"#);
    let r = build(&f.input());
    assert!(!r.summary.contains("stale"), "{}", r.summary);
    assert!(r.summary.contains("current-mod"), "{}", r.summary);

    // Legacy without bootId, same pid, but written before boot start -> stale!
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.32", "pid": 412, "written": "2026-11-10T11:00:01Z",
        "bootStarted": "2026-11-10T11:00:00Z",
        "side": "client", "exe": {"name": "enshrouded.exe", "verified": true}, "policy": "verified-only", "hooks": true,
        "profile": {"mode": "active", "id": "my-mods", "generation": 3},
        "paths": {"game": r"Z:\var\home\frostling\Enshrouded"}, "chain": [], "plugins": [], "errors": [],
    })).unwrap());
    f.w("kiln/state/mods.json", br#"{"format":1,"pid":412,"written":"2026-11-10T10:59:50Z","generation":3,"mods":[{"id":"earlier-run-mod","version":"1.0.0","state":"loaded"}]}"#);
    let r = build(&f.input());
    assert!(r.summary.contains("stale"), "{}", r.summary);
    assert!(!r.summary.contains("earlier-run-mod"), "{}", r.summary);
}

#[test]
fn optiscaler_dbghelp_wine_and_vk_insert_conflict_emit_findings() {
    let f = Fx::healthy("optiscaler-diag");
    f.w("dbghelp.dll", crate::pe::build_test_dll(&["SymInitialize"], b"OptiScaler.ini"));
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=auto\n");
    f.w("kiln/kiln.json", br#"{"ui":{"overlay":"on"}}"#);
    let mut input = f.input();
    input.install.as_mut().unwrap().platform = Platform::Proton;
    let r = build(&input);

    assert!(!r.findings.iter().any(|x| x.id == "optiscaler-dbghelp-wine"), "no failed assembly load");
    let log = std::fs::read_to_string(f.game.join("kiln/logs/kiln.log")).unwrap();
    f.w("kiln/logs/kiln.log", format!("{log}[E 11:00:00.060] [kiln] clr: loading Kiln.Host.Entry.Init failed (0x8007013d)\n"));
    let failed = build(&input);
    let dbg = finding(&failed, "optiscaler-dbghelp-wine");
    assert_eq!(dbg.level, Level::Problem);
    assert!(dbg.text.contains("dbghelp.dll") && dbg.text.contains("update Kiln") && !dbg.text.contains("dxgi.dll"), "{}", dbg.text);

    // once a start shows .NET up beside it (Kiln repairs that now), it is no problem any more
    f.w("kiln/logs/kiln.log", format!("{log}[I 11:00:00.200] [kiln] clr: .NET up in 42 ms, Kiln.Host initialised in 15 ms\n"));
    assert!(!build(&input).findings.iter().any(|x| x.id == "optiscaler-dbghelp-wine" || x.id == "foreign-dbghelp"));
    f.w("kiln/logs/kiln.log", log);

    let key = finding(&r, "optiscaler-menu-key");
    assert_eq!(key.level, Level::Warning);
    assert!(key.text.contains("Insert"), "{}", key.text);

    // Windows platform: dbghelp-wine does not trigger, menu-key conflict still triggers
    let mut win_input = f.input();
    win_input.install.as_mut().unwrap().platform = Platform::Windows;
    let r_win = build(&win_input);
    assert!(!r_win.findings.iter().any(|x| x.id == "optiscaler-dbghelp-wine"), "{:#?}", r_win.findings);
    assert_eq!(finding(&r_win, "optiscaler-menu-key").level, Level::Warning);

    // Rebinding OptiScaler's ShortcutKey away from Insert clears optiscaler-menu-key
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=auto\nShortcutKey=0x24\n");
    assert!(!build(&input).findings.iter().any(|x| x.id == "optiscaler-menu-key"));

    // Reset OptiScaler to Insert, rebind Kiln's menu key in profile config keybinds.json -> clears optiscaler-menu-key
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=auto\n");
    let kb_dir = f.root.join("data/profiles/my-mods/config");
    std::fs::create_dir_all(&kb_dir).unwrap();
    std::fs::write(kb_dir.join("keybinds.json"), br#"{"bindings":{"kiln.menu":"F8"}}"#).unwrap();
    assert!(!build(&input).findings.iter().any(|x| x.id == "optiscaler-menu-key"));

    // Reset keybinds to Insert, turn OverlayMenu=false -> clears optiscaler-menu-key
    std::fs::write(kb_dir.join("keybinds.json"), br#"{"bindings":{"kiln.menu":"Insert"}}"#).unwrap();
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=false\n");
    assert!(!build(&input).findings.iter().any(|x| x.id == "optiscaler-menu-key"));

    // OverlayMenu=0 with inline comment also clears optiscaler-menu-key; ShortcutKey=0x2D with inline comment triggers it
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=0 ; off\n");
    assert!(!build(&input).findings.iter().any(|x| x.id == "optiscaler-menu-key"));
    f.w("OptiScaler.ini", "[Menu]\nOverlayMenu=auto\nShortcutKey=0x2D ; Insert\n");
    assert_eq!(finding(&build(&input), "optiscaler-menu-key").level, Level::Warning);

    // "None", empty, Wheel*, Pad:*, Key45, and malformed active keybinds.json all keep Insert active in Kiln.Ui
    for raw in [
        r#"{"bindings":{"kiln.menu":"None"}}"#,
        r#"{"bindings":{"kiln.menu":""}}"#,
        r#"{"bindings":{"kiln.menu":"WheelUp"}}"#,
        r#"{"bindings":{"kiln.menu":"Pad:A"}}"#,
        r#"{"bindings":{"kiln.menu":"Key45"}}"#,
        "{bad json",
    ] {
        std::fs::write(kb_dir.join("keybinds.json"), raw).unwrap();
        assert_eq!(finding(&build(&input), "optiscaler-menu-key").level, Level::Warning, "expected Insert warning for {raw}");
    }
    // Malformed active profile keybinds.json must not fall through to legacy kiln/config/keybinds.json
    f.w("kiln/config/keybinds.json", br#"{"bindings":{"kiln.menu":"F8"}}"#);
    std::fs::write(kb_dir.join("keybinds.json"), "{bad json").unwrap();
    assert_eq!(finding(&build(&input), "optiscaler-menu-key").level, Level::Warning);
}

/// A server tool's own dbghelp.dll beside the game under Wine: .NET did not start (0x8007013d) and no C# mod ran.
#[test]
fn a_tools_dbghelp_is_named_and_is_the_likely_reason_when_net_did_not_start() {
    let f = Fx::healthy("foreign-dbghelp");
    let wide = |s: &str| -> Vec<u8> { s.encode_utf16().flat_map(|u| u.to_le_bytes()).collect() };
    let mut version = vec![0u8; 6];
    for (key, value) in [("VS_VERSION_INFO", ""), ("CompanyName", "Some\nCompany"), ("FileDescription", "Some Tool")] {
        version.extend(wide(&format!("{key}\0")));
        version.resize(version.len().next_multiple_of(4), 0);
        version.extend(wide(&format!("{value}\0")));
        version.resize(version.len().next_multiple_of(4) + 6, 0);
    }
    f.w("dbghelp.dll", crate::pe::build_test_dll(&["MiniDumpWriteDump"], &version));
    let mut input = f.input();
    input.install.as_mut().unwrap().platform = Platform::Wine;
    let r = build(&input);
    let note = finding(&r, "foreign-dbghelp");
    assert_eq!(note.level, Level::Info);
    assert!(note.text.contains("dbghelp.dll") && note.text.contains("(Some Tool, Some?Company)"), "{}", note.text);

    let failed = "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\n\
        [W 11:00:00.050] [kiln] clr: load_assembly(Kiln.Api.dll) failed (0x8007013d); trying the isolated loader\n\
        [E 11:00:00.060] [kiln] clr: loading Kiln.Host.Entry.Init failed (0x8007013d)\n\
        [I 11:00:00.100] [kiln] boot complete; handing control to the game\n";
    f.w("kiln/logs/kiln.log", failed);
    let r = build(&input);
    let why = finding(&r, "foreign-dbghelp");
    assert_eq!(why.level, Level::Problem);
    assert!(why.text.contains("0x8007013d") && !why.text.contains("Move") && why.text.contains("update Kiln"), "{}", why.text);
    assert_eq!(finding(&r, "clr-failed").level, Level::Problem);
    // EML's own loader has only that one function too
    f.w("dbghelp.dll", crate::pe::build_test_dll(&["MiniDumpWriteDump"], b"EML_LOG_FILE_PATH"));
    assert!(finding(&build(&input), "foreign-dbghelp").text.contains("(EML"));

    // on Windows .NET asks dbghelp.dll for nothing: not the reason there
    input.install.as_mut().unwrap().platform = Platform::Windows;
    assert!(!build(&input).findings.iter().any(|x| x.id == "foreign-dbghelp"));
    f.w("dbghelp.dll", crate::pe::build_test_dll(&["MiniDumpWriteDump"], b"a tool"));
    let r = build(&input);
    assert_eq!(finding(&r, "foreign-dbghelp").level, Level::Info);
    assert!(finding(&r, "foreign-dbghelp").text.contains("no name or version in it"));
}

#[test]
fn dbghelp_is_only_a_note_on_an_unrelated_clr_failure() {
    let f = Fx::healthy("dbghelp-unrelated");
    f.w("dbghelp.dll", crate::pe::build_test_dll(&["MiniDumpWriteDump"], b"another tool"));
    let mut input = f.input();
    input.install.as_mut().unwrap().platform = Platform::Proton;
    f.w("kiln/logs/kiln.log", "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\n\
        [E 11:00:00.060] [kiln] clr: loading Kiln.Host.Entry.Init failed (0x8007007e)\n");
    let r = build(&input);
    assert_eq!(finding(&r, "clr-failed").level, Level::Problem);
    assert_eq!(finding(&r, "foreign-dbghelp").level, Level::Info);
}

#[test]
fn recovered_clr_boot_with_reused_pid_overrides_stale_boot_json_clr_error() {
    let f = Fx::healthy("clr-reused-pid");
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.32", "pid": 412, "written": "2026-12-07T18:00:01Z",
        "bootStarted": "2026-12-07T18:00:00.500Z", "bootId": "old00000000000000000000000000001",
        "side": "client", "exe": {"name": "enshrouded.exe", "verified": true}, "policy": "verified-only", "hooks": true,
        "clr": {"started": false, "error": "the .NET host did not start (kiln.log, [clr] lines)"},
        "profile": {"mode": "active", "id": "my-mods", "generation": 3},
        "paths": {"game": r"Z:\var\home\frostling\Enshrouded"}, "chain": [], "plugins": [], "errors": [],
    })).unwrap());
    f.w("kiln/logs/kiln.log",
        "[I 18:00:00.000] [kiln] Kiln 0.2.0-dev starting (pid 412)\n\
         [I 18:00:01.000] [kiln] clr: .NET up in 42 ms, Kiln.Host initialised in 15 ms\n");
    let r = build(&f.input());
    assert!(!r.findings.iter().any(|x| x.id == "clr-failed"), "{:#?}", r.findings);
}

#[test]
fn launcher_log_and_report_logs_keep_newest_tail_when_size_limit_cuts() {
    // 1. Reproduce HTR's stuck report: large state JSON files + mod logs consume nearly all of TOTAL_MAX,
    // leaving small room (or prioritizing Kiln logs). launcher/launcher.log MUST keep 2026-12-08 newest entries,
    // never keep 2026-12-07 entries while truncating away 2026-12-08!
    let f = Fx::healthy("htr-tail-budget");
    // Write 14 oversized state JSON files (~440 KB each, ~6.1 MB total; note FILE_MAX is 512 KiB).
    let filler = format!("{{\"entries\":\"{}\"}}", "x".repeat(440 * 1024));
    for i in 0..14 {
        f.w(&format!("kiln/state/pad-{i:02}.json"), &filler);
    }
    let mut launcher = String::new();
    for i in 0..1600 {
        use std::fmt::Write;
        let _ = writeln!(launcher, "2026-12-07T12:00:{:02}Z status: old background entry #{i:04} padding padding padding", i % 60);
    }
    for i in 0..80 {
        use std::fmt::Write;
        let _ = writeln!(launcher, "2026-12-08T18:05:{:02}Z report: newest entry #{i:02} after game launch", i % 60);
    }
    std::fs::create_dir_all(f.root.join("data/logs")).unwrap();
    std::fs::write(f.root.join("data/logs/launcher.log"), &launcher).unwrap();

    let r = build(&f.input());
    let got = file(&r, "launcher/launcher.log").expect("launcher/launcher.log present");
    assert!(
        got.contains("2026-12-08T18:05:") && got.contains("report: newest entry #79 after game launch"),
        "launcher.log dropped newest Dec 8 entries! Head was:\n{}",
        &got[..got.len().min(600)]
    );

    // 2. Direct Ctx budget test across every log type when TOTAL_MAX forces mid-file truncation:
    // MUST keep newest tail lines on a clean line boundary with `[... truncated N earlier bytes ...]` header.
    let red = red(&f.root);
    let sample_log: String = (0..60)
        .map(|i| format!("2026-12-08T18:{:02}:00Z line-{i:02}: payload payload payload\n", i))
        .collect();
    let sample_jsonl: String = (0..40)
        .map(|i| format!("{{\"seq\":{i},\"world\":\"server\",\"note\":\"entry-{i:02}-padding-padding\"}}\n"))
        .collect();

    for (name, body, sentinel) in [
        ("launcher/launcher.log", sample_log.as_str(), "line-59: payload"),
        ("game/kiln/logs/kiln.log", sample_log.as_str(), "line-59: payload"),
        ("game/enshrouded.log", sample_log.as_str(), "line-59: payload"),
        ("game/BuildingTools.log", sample_log.as_str(), "line-59: payload"),
        ("mod-data/kiln-auto-loot/kiln-auto-loot.log", sample_log.as_str(), "line-59: payload"),
        ("game/kiln/logs/tick-stats.jsonl", sample_jsonl.as_str(), "\"seq\":39"),
    ] {
        let mut cx = Ctx {
            game: Some(&f.game),
            red: &red,
            exclude: &[],
            files: Vec::new(),
            left_out: Vec::new(),
            total: TOTAL_MAX - 320,
            errors: Vec::new(),
            findings: Vec::new(),
        };
        cx.add_log_text(name, body, Some("... (older lines left out)"));
        assert!(cx.total <= TOTAL_MAX, "{name}: exceeded TOTAL_MAX ({} > {TOTAL_MAX})", cx.total);
        let written = std::str::from_utf8(&cx.files[0].1).unwrap();
        assert!(written.starts_with("[... truncated "), "{name}: expected tail truncation header, got:\n{written}");
        assert!(written.contains("earlier bytes"), "{name}: expected dropped-bytes count in header, got:\n{written}");
        assert!(written.contains(sentinel), "{name}: newest line {sentinel:?} was cut off!\n{written}");
        // Clean line boundary after header: second line must be a complete log/jsonl line, never a split prefix.
        let rest = written.split_once('\n').expect("header newline").1;
        let first_kept = rest.lines().next().expect("kept line");
        assert!(
            first_kept.starts_with("2026-12-08T18:") || first_kept.starts_with("{\"seq\":"),
            "{name}: first kept line is partial (not line-aligned): {first_kept:?}"
        );
    }
}

#[test]
fn open_game_log_allows_active_writer_with_delete_sharing() {
    let f = Fx::healthy("open-game-log-share");
    let log_path = f.game.join("enshrouded.log");
    std::fs::write(&log_path, "[I 00:00:01,000] [app] alive line\n").unwrap();

    #[cfg(windows)]
    let _held = {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            DELETE, FILE_GENERIC_READ, FILE_GENERIC_WRITE, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE,
        };
        std::fs::OpenOptions::new()
            .access_mode(FILE_GENERIC_READ | FILE_GENERIC_WRITE | DELETE)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)
            .open(&log_path)
            .expect("open log with delete share")
    };
    #[cfg(not(windows))]
    let _held = std::fs::OpenOptions::new().read(true).write(true).open(&log_path).expect("open log for write");

    let got = read_game_log(&f.game, GAME_LOGS[0]).expect("read_game_log should not fail when writer holds handle").expect("some");
    assert!(got.text.contains("alive line"), "{}", got.text);
}

#[test]
fn tail_truncate_handles_tiny_budgets_utf8_boundaries_crlf_and_huge_lines() {
    let f = Fx::healthy("tail-truncate-edge-cases");
    let red = red(&f.root);

    // 1. Body already fits in `left`, only the prepended `note` pushed `t` over `left`:
    // MUST keep line 1 intact instead of dropping it or saying "truncated 0 earlier bytes".
    let small_body = "first line\nsecond line\n";
    let mut cx_fit = Ctx {
        game: Some(&f.game),
        red: &red,
        exclude: &[],
        files: Vec::new(),
        left_out: Vec::new(),
        total: TOTAL_MAX - 100,
        errors: Vec::new(),
        findings: Vec::new(),
    };
    cx_fit.add_log_text("game/test.log", small_body, Some(&"n".repeat(90)));
    assert!(cx_fit.total <= TOTAL_MAX);
    let kept_fit = std::str::from_utf8(&cx_fit.files[0].1).unwrap();
    assert_eq!(kept_fit, small_body, "body fit inside remaining budget, should not drop line 1: {kept_fit:?}");

    // 2. Tiny remaining budgets (0, 10, smaller than truncation header) must return empty and never exceed TOTAL_MAX.
    let too_big = "line1\nline2\nline3\n".repeat(10);
    for budget in [0usize, 10, 40] {
        let mut cx = Ctx {
            game: Some(&f.game),
            red: &red,
            exclude: &[],
            files: Vec::new(),
            left_out: Vec::new(),
            total: TOTAL_MAX - budget,
            errors: Vec::new(),
            findings: Vec::new(),
        };
        cx.add_log_text("game/tiny.log", &too_big, None);
        assert!(cx.total <= TOTAL_MAX, "budget {budget}: total {} > {TOTAL_MAX}", cx.total);
        assert!(cx.files[0].1.is_empty(), "budget {budget}: expected empty when header does not fit, got {:?}", String::from_utf8_lossy(&cx.files[0].1));
    }

    // 3. Multi-byte UTF-8 characters (2-byte and 4-byte) right across the cut point, plus single huge line with no newline.
    let single_huge_utf8 = "🦀".repeat(120); // 480 bytes, zero newlines
    for budget in [90usize, 91, 92, 93, 120] {
        let mut cx = Ctx {
            game: Some(&f.game),
            red: &red,
            exclude: &[],
            files: Vec::new(),
            left_out: Vec::new(),
            total: TOTAL_MAX - budget,
            errors: Vec::new(),
            findings: Vec::new(),
        };
        cx.add_log_text("game/utf8.log", &single_huge_utf8, None);
        assert!(cx.total <= TOTAL_MAX, "budget {budget}: exceeded TOTAL_MAX");
        let s = std::str::from_utf8(&cx.files[0].1).expect("valid utf8 after tail_truncate");
        assert!(s.contains('🦀') || s.is_empty());
    }

    // 4. CRLF lines and missing trailing newline: keep full trailing line(s) cleanly.
    let crlf = "old-1\r\nold-2\r\nold-3\r\nnewest-line-without-lf";
    let mut cx_crlf = Ctx {
        game: Some(&f.game),
        red: &red,
        exclude: &[],
        files: Vec::new(),
        left_out: Vec::new(),
        total: TOTAL_MAX - 120,
        errors: Vec::new(),
        findings: Vec::new(),
    };
    cx_crlf.add_log_text("game/crlf.log", crlf, None);
    assert!(cx_crlf.total <= TOTAL_MAX);
    let kept_crlf = std::str::from_utf8(&cx_crlf.files[0].1).unwrap();
    assert!(kept_crlf.ends_with("newest-line-without-lf"), "{kept_crlf:?}");
}

#[test]
fn unreadable_launcher_log_is_reported_once_and_readable_once() {
    let f = Fx::healthy("launcher-log-once");
    std::fs::create_dir_all(f.root.join("data/logs")).unwrap();
    // Make launcher.log a directory so tail() returns Err("not a file")!
    std::fs::create_dir_all(f.root.join("data/logs/launcher.log")).unwrap();
    let r = build(&f.input());
    let hits: Vec<&String> = r.errors.iter().filter(|e| e.starts_with("launcher.log:")).collect();
    assert_eq!(hits.len(), 1, "expected exactly one launcher.log error, got: {hits:?}");

    // Readable launcher.log is also included exactly once.
    std::fs::remove_dir(f.root.join("data/logs/launcher.log")).unwrap();
    std::fs::write(f.root.join("data/logs/launcher.log"), "2026-12-08T18:00:00Z started\n").unwrap();
    let r2 = build(&f.input());
    assert_eq!(r2.files.iter().filter(|(n, _)| n == "launcher/launcher.log").count(), 1);
}

#[test]
fn redact_word_in_place_catches_unicode_and_mixed_case_without_leaks() {
    let mut r = Redactor::new(Some(r"C:\Users\ÜserName"), Some("ÜserName"), Some("HostBox"));
    r.add_players_from("[I 12:00:00.000] [kiln] players: joined slot 0 entity 1 'StraßeSpieler' (steam 76561198000000001)\n");
    let raw = "path=C:\\Users\\üsername\\log.txt upper=ÜSERNAME lower=üsername player=STRAẞESPIELER and straßespieler <player>";
    let out = redact(raw, &r);
    assert!(!out.to_lowercase().contains("üsername"), "user leaked: {out}");
    assert!(!out.to_lowercase().contains("straßespieler"), "player leaked: {out}");
    assert!(out.contains("<home>"), "{out}");
    assert!(out.contains("<user>"), "{out}");
    assert!(out.contains("<player>"), "{out}");
}

#[test]
fn newer_mods_for_receipt_matches_install_status_parity() {
    let f = Fx::healthy("newer-mods-parity");
    let receipt_path = f.game.join("kiln/.install.json");
    let orig_receipt = std::fs::read(&receipt_path).unwrap();

    // Missing receipt -> no newer-mods finding.
    std::fs::remove_file(&receipt_path).unwrap();
    let r_none = build(&f.input());
    assert!(!r_none.findings.iter().any(|x| x.id == "newer-mods"));

    // Corrupt receipt -> error recorded, no newer-mods finding.
    f.w("kiln/.install.json", "{not-json");
    let r_bad = build(&f.input());
    assert!(!r_bad.findings.iter().any(|x| x.id == "newer-mods"));
    assert!(r_bad.errors.iter().any(|e| e.contains("kiln/.install.json")));

    // Installed older Kiln (0.2.0-dev.22 in Fx::healthy) + enabled mod built against 0.2.0-dev.32.28 -> newer-mods warning.
    std::fs::write(&receipt_path, orig_receipt).unwrap();
    let dirs = DataDirs::at(f.root.join("data"));
    let hash = format!("kdh1:{}", "a".repeat(64));
    let mod_dir = dirs.library_entry(ModKind::Kiln, "future-mod", "1.0.0", &hash).unwrap();
    std::fs::create_dir_all(&mod_dir).unwrap();
    std::fs::write(
        mod_dir.join("kiln.mod.json"),
        serde_json::json!({
            "format": 1,
            "id": "future-mod",
            "name": "Future Mod",
            "version": "1.0.0",
            "apiVersion": "0.2",
            "side": "both",
            "kilnBuild": { "version": "0.2.0-dev.32.28" }
        }).to_string(),
    ).unwrap();
    crate::manifest::read_kiln(&mod_dir).unwrap();
    let prof_dir = dirs.profile("my-mods");
    std::fs::create_dir_all(&prof_dir).unwrap();
    std::fs::write(
        prof_dir.join("meta.json"),
        serde_json::json!({
            "format": 1,
            "id": "my-mods",
            "name": "My mods",
            "created": "2026-12-01T00:00:00Z",
            "updated": "2026-12-01T00:00:00Z",
            "generation": 1,
            "mods": { "kiln": [{ "id": "future-mod", "version": "1.0.0", "hash": &hash, "enabled": true }] }
        }).to_string(),
    ).unwrap();
    crate::profile::get(&dirs, "my-mods").unwrap();
    f.profile(
        serde_json::json!(false),
        serde_json::json!({"kiln": [{"id": "future-mod", "version": "1.0.0", "path": mod_dir.display().to_string()}]}),
    );
    let install = crate::game::inspect_with(&f.game, &[], &dirs.root).unwrap();
    let st = crate::install::status(&dirs, &install).unwrap();
    let from_status = crate::game::newer_mods(&dirs, &st, Some("my-mods"));
    assert_eq!(from_status.len(), 1, "expected future-mod from install::status: {from_status:?}");
    assert_eq!(
        from_status,
        crate::game::newer_mods_for_receipt(&dirs, st.receipt.as_ref(), Some("my-mods")),
    );
    let r_newer = build(&f.input());
    let finding = r_newer.findings.iter().find(|x| x.id == "newer-mods").expect("newer-mods finding");
    assert!(finding.text.contains("future-mod"), "{}", finding.text);
}

#[test]
fn prefer_system32_status_appears_in_support_report_summary_and_findings() {
    let f = Fx::healthy("ps32-summary");
    f.rm("kiln/state/boot.json");
    f.rm("kiln/logs/proxy.log");
    let mut input = f.input();
    input.prefer_system32 = Some(crate::report::PreferSystem32Report {
        launcher: Some(true),
        steam: Some(true),
        game: Some(true),
    });
    let r = build(&input);
    assert!(r.summary.contains("Prefer system images: yes: inherited from what started the launcher"), "{}", r.summary);
    assert!(r.summary.contains("Steam PreferSystem32: yes (steam.exe has PreferSystem32Images)"), "{}", r.summary);
    assert!(r.summary.contains("PreferSystem32: yes (enshrouded.exe has PreferSystem32Images)"), "{}", r.summary);
    let n = finding(&r, "not-loaded");
    assert!(n.text.contains("PreferSystem32Images") && n.text.contains("Steam > Exit"), "{}", n.text);

    // Clean state: explicit "no" lines, no PreferSystem32 finding
    let clean = Fx::healthy("ps32-clean");
    let mut clean_input = clean.input();
    clean_input.prefer_system32 = Some(crate::report::PreferSystem32Report {
        launcher: Some(false),
        steam: Some(false),
        game: Some(false),
    });
    let r_clean = build(&clean_input);
    assert!(r_clean.summary.contains("Prefer system images: no"), "{}", r_clean.summary);
    assert!(r_clean.summary.contains("Steam PreferSystem32: no"), "{}", r_clean.summary);
    assert!(r_clean.summary.contains("PreferSystem32: no"), "{}", r_clean.summary);
    assert!(!ids(&r_clean).contains(&"not-loaded"));

    // Dedicated server with game PreferSystem32: names enshrouded_server.exe, never advises Steam > Exit
    let srv = Fx::healthy("ps32-server");
    srv.rm("kiln/state/boot.json");
    srv.rm("kiln/logs/proxy.log");
    let mut srv_inst = srv.install(Platform::Windows);
    srv_inst.kind = GameKind::Server;
    srv_inst.exe = "enshrouded_server.exe".into();
    let mut srv_input = srv.input();
    srv_input.install = Some(srv_inst);
    srv_input.prefer_system32 = Some(crate::report::PreferSystem32Report {
        launcher: Some(true),
        steam: Some(true),
        game: Some(true),
    });
    let r_srv = build(&srv_input);
    assert!(r_srv.summary.contains("PreferSystem32: yes (enshrouded_server.exe has PreferSystem32Images)"), "{}", r_srv.summary);
    let n_srv = finding(&r_srv, "not-loaded");
    assert!(n_srv.text.contains("enshrouded_server.exe") && !n_srv.text.contains("Steam > Exit"), "{}", n_srv.text);
}

#[test]
fn library_diagnostics_follow_the_same_boot_and_never_export_raw_report_fields() {
    let f = Fx::healthy("library-report");
    let mut snapshot: serde_json::Value = serde_json::from_str(
        include_str!("../../../schema/fixtures/libraries/state/mismatch.json")).unwrap();
    snapshot["pid"] = 412.into();
    snapshot["written"] = "2026-11-10T11:00:01Z".into();
    let shop = snapshot["mods"].as_array().unwrap().iter().position(|m| m["id"] == "shop").unwrap();
    let note = snapshot["mods"][shop]["library"]["members"][0]["summary"].as_str().unwrap().to_string();
    let read = |v: &serde_json::Value| {
        f.w("kiln/state/mods.json", v.to_string());
        build(&f.input())
    };
    let valid = read(&snapshot);
    assert!(valid.summary.contains(&note), "{}", valid.summary);
    assert!(valid.summary.contains("shop > market"));
    snapshot["pid"] = 999.into();
    assert!(!read(&snapshot).summary.contains(&note));
    snapshot["pid"] = 412.into();
    snapshot["mods"][shop]["library"]["members"][0]["summary"] = "unverified-private-payload".into();
    let invalid = read(&snapshot);
    assert!(!invalid.summary.contains("unverified-private-payload"));
    let raw = file(&invalid, "game/kiln/state/mods.json").unwrap();
    assert!(raw.contains("shop") && !raw.contains("unverified-private-payload"));
}

#[test]
fn library_support_never_attaches_unparsed_or_misplaced_evidence() {
    let f = Fx::healthy("library-partial");
    for source in [
        r#"{"mods":[{"id":"market","libr\u0061ry":{"opaque":"private-payload"}"#,
        r#"{"mods":{"library":{"opaque":"private-payload"}}}"#,
        r#"{"mods":[],"library":{"opaque":"private-payload"}}"#,
        r#"{"mods":[{"id":"market","meta":{"library":{"opaque":"private-payload"}}}]}"#,
    ] {
        f.w("kiln/state/mods.json", source);
        let report = build(&f.input());
        let raw = file(&report, "game/kiln/state/mods.json").unwrap();
        assert!(!raw.contains("private-payload"), "{raw}");
        assert!(!report.summary.contains("private-payload"));
    }
}

#[test]
fn library_support_keeps_only_a_verified_bounded_call_refusal() {
    let f = Fx::healthy("library-reentry");
    let mut snapshot: serde_json::Value = serde_json::from_str(
        include_str!("../../../schema/fixtures/libraries/state/recursion.json")).unwrap();
    snapshot["pid"] = 412.into();
    snapshot["written"] = "2026-11-10T11:00:01Z".into();
    let read = |v: &serde_json::Value| {
        f.w("kiln/state/mods.json", v.to_string());
        build(&f.input())
    };
    let initial = read(&snapshot);
    assert!(initial.summary.contains("Reentrant from shop"), "{}", initial.summary);
    assert!(initial.summary.contains("market:api.quote > market:api.price > market:api.quote"));
    let quote = snapshot["mods"][0]["library"]["members"].as_array_mut().unwrap().iter_mut()
        .find(|m| m["id"] == "market:api.quote").unwrap();
    quote["lastCallRefusal"]["path"][0] = "bad/private/path".into();
    let invalid = read(&snapshot);
    assert!(!invalid.summary.contains("Reentrant"));
    assert!(!file(&invalid, "game/kiln/state/mods.json").unwrap().contains("bad/private"));
}

#[test]
fn library_support_shows_unmatched_order_requests_without_disclosing_input() {
    let f = Fx::healthy("library-unmatched");
    let mut snapshot: serde_json::Value = serde_json::from_str(
        include_str!("../../../schema/fixtures/libraries/state/unmatched.json")).unwrap();
    snapshot["pid"] = 412.into();
    snapshot["written"] = "2026-11-10T11:00:01Z".into();
    let read = |v: &serde_json::Value| {
        f.w("kiln/state/mods.json", v.to_string());
        build(&f.input())
    };
    let initial = read(&snapshot);
    assert!(initial.summary.contains("no matching listener"), "{}", initial.summary);
    assert!(!initial.summary.contains("loyalty"));
    let market = snapshot["mods"].as_array_mut().unwrap().iter_mut().find(|m| m["id"] == "market").unwrap();
    let discount = market["library"]["members"].as_array_mut().unwrap().iter_mut()
        .find(|m| m["id"] == "market:api.discount").unwrap();
    discount["order"][0]["unmatchedAfter"] = "secret-listener".into();
    let invalid = read(&snapshot);
    assert!(!invalid.summary.contains("no matching listener"));
    assert!(!file(&invalid, "game/kiln/state/mods.json").unwrap().contains("secret-listener"));
}

#[test]
fn library_support_preserves_a_verified_transitive_path_and_excludes_modified_ones() {
    let f = Fx::healthy("library-dependency-report");
    let mut snapshot: serde_json::Value = serde_json::from_str(
        include_str!("../../../schema/fixtures/libraries/state/dependency.json")).unwrap();
    snapshot["pid"] = 412.into();
    snapshot["written"] = "2026-11-10T11:00:01Z".into();
    let shop = snapshot["mods"].as_array().unwrap().iter().position(|m| m["id"] == "shop").unwrap();
    let read = |v: &serde_json::Value| {
        f.w("kiln/state/mods.json", v.to_string());
        build(&f.input()).summary
    };
    let path = "shop > market > catalog > price-index";
    let initial = read(&snapshot);
    assert!(initial.contains(path), "{initial}");
    assert!(!initial.contains("private-catalog-folder"));
    for value in ["../unsafe", "catalog\n", "unknown", "shop", "private-catalog-folder"] {
        snapshot["mods"][shop]["library"]["members"][0]["chain"][2] = value.into();
        assert!(!read(&snapshot).contains("shop > market >"));
    }
    snapshot["mods"][shop]["library"]["members"][0]["chain"] = serde_json::json!(vec!["shop"; 17]);
    assert!(!read(&snapshot).contains("shop > market >"));
}

#[test]
fn library_diagnostic_chain_can_end_at_the_required_contributor() {
    let f = Fx::healthy("library-data-report");
    let mut snapshot: serde_json::Value = serde_json::from_str(
        include_str!("../../../schema/fixtures/libraries/state/overridden.json")).unwrap();
    snapshot["pid"] = 412.into();
    snapshot["written"] = "2026-11-10T11:00:01Z".into();
    let shop = snapshot["mods"].as_array().unwrap().iter().position(|m| m["id"] == "shop").unwrap();
    let read = |v: &serde_json::Value| {
        f.w("kiln/state/mods.json", v.to_string());
        build(&f.input()).summary
    };
    let valid = read(&snapshot);
    assert!(valid.contains("shop > market > rates") && valid.contains("Restore the named edit from rates"), "{valid}");
    assert!(!valid.contains("market:torch") && !valid.contains("starter"));
    for id in ["../rates", "other", "bad\nid"] {
        snapshot["mods"][shop]["library"]["members"][0]["chain"][2] = id.into();
        assert!(!read(&snapshot).contains("shop > market >"));
    }
}

#[test]
fn library_diagnostic_chain_can_end_at_a_verified_cold_pack() {
    let f = Fx::healthy("library-pack-report");
    let mut snapshot: serde_json::Value = serde_json::from_str(
        include_str!("../../../schema/fixtures/libraries/state/repacked.json")).unwrap();
    snapshot["pid"] = 412.into();
    snapshot["written"] = "2026-11-10T11:00:01Z".into();
    let shop = snapshot["mods"].as_array().unwrap().iter().position(|m| m["id"] == "mint-shop").unwrap();
    let read = |v: &serde_json::Value| {
        f.w("kiln/state/mods.json", v.to_string());
        build(&f.input()).summary
    };
    let valid = read(&snapshot);
    assert!(valid.contains("mint-shop > mint > amber") && valid.contains("Restore the verified data pack amber"), "{valid}");
    assert!(!valid.contains("amber:coin") && !valid.contains("currencies.json"));
    snapshot["mods"][shop]["library"]["members"][0]["chain"][2] = "../amber".into();
    assert!(!read(&snapshot).contains("mint-shop > mint >"));
}

// ---------------------------------------------------------------- build packs and build-record verification (row 20l)

struct PackSpec<'a> {
    id: &'a str,
    created: &'a str,
    kiln_min: &'a str,
    kiln_max: &'a str,
    side: &'a str,
    exe_sha: &'a str,
    record_json: serde_json::Value,
    overlay_json: Option<serde_json::Value>,
    regmap_json: Option<serde_json::Value>,
    engine_profile: Option<(&'a str, serde_json::Value)>,
    withdrawn: bool,
    withdrawn_reason: &'a str,
}

impl<'a> PackSpec<'a> {
    fn valid(id: &'a str, created: &'a str, kiln_min: &'a str, kiln_max: &'a str, side: &'a str, exe_sha: &'a str) -> Self {
        Self {
            id,
            created,
            kiln_min,
            kiln_max,
            side,
            exe_sha,
            record_json: serde_json::json!({
                "sha256": exe_sha,
                "side": side,
                "record": 2,
                "verified": true,
                "note": "verified by pack",
            }),
            overlay_json: Some(serde_json::json!({
                "format": 1,
                "overlay": 1,
                "side": side,
                "symbols": {},
            })),
            regmap_json: Some(serde_json::json!({
                "regmap": 1,
                "side": side,
                "exeSha256": exe_sha,
                "verified": true,
                "provenBy": "lab",
            })),
            engine_profile: None,
            withdrawn: false,
            withdrawn_reason: "",
        }
    }
}

/// Writes an installed pack folder under `kiln/packs/<folder>` matching the launcher's on-disk layout
/// (`installed.json`, `kiln-pack.json`, and listed JSON files). Does not require the `zip` feature.
fn write_installed_pack(f: &Fx, folder: &str, spec: &PackSpec<'_>) -> PathBuf {
    let pack_dir = f.game.join("kiln/packs").join(folder);
    let mut files: Vec<(String, Vec<u8>)> = Vec::new();
    let rec_rel = format!("sigdb/builds/{}/{}.json", spec.side, spec.exe_sha);
    files.push((rec_rel, serde_json::to_vec(&spec.record_json).unwrap()));
    if let Some(ov) = &spec.overlay_json {
        files.push((format!("sigdb/overlay/{}.json", spec.side), serde_json::to_vec(ov).unwrap()));
    }
    if let Some(rm) = &spec.regmap_json {
        files.push((format!("regmap/{}/{}.json", spec.side, spec.exe_sha), serde_json::to_vec(rm).unwrap()));
    }
    if let Some((build_num, prof)) = &spec.engine_profile {
        files.push((format!("sigdb/engine/{}/{build_num}.json", spec.side), serde_json::to_vec(prof).unwrap()));
    }
    for (rel, bytes) in &files {
        let p = pack_dir.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, bytes).unwrap();
    }
    let listed: Vec<serde_json::Value> = files
        .iter()
        .map(|(rel, bytes)| serde_json::json!({
            "path": rel,
            "sha256": crate::hash::sha256_hex(bytes),
            "size": bytes.len(),
        }))
        .collect();
    let manifest = serde_json::to_vec(&serde_json::json!({
        "format": 1,
        "id": spec.id,
        "created": spec.created,
        "kiln": { "min": spec.kiln_min, "max": spec.kiln_max },
        "builds": [{ "side": spec.side, "sha256": spec.exe_sha, "verified": true }],
        "files": listed,
    }))
    .unwrap();
    std::fs::write(pack_dir.join("kiln-pack.json"), &manifest).unwrap();
    let entry = serde_json::json!({
        "id": spec.id,
        "file": format!("{}.zip", spec.id),
        "sha256": "1".repeat(64),
        "size": 1024,
        "manifest_sha256": crate::hash::sha256_hex(&manifest),
        "created": spec.created,
        "kiln": { "min": spec.kiln_min, "max": spec.kiln_max },
        "builds": [{ "side": spec.side, "sha256": spec.exe_sha }],
        "withdrawn": spec.withdrawn,
        "reason": spec.withdrawn_reason,
    });
    let installed = serde_json::json!({
        "format": 1,
        "installed": spec.created,
        "index": crate::buildpacks::INDEX_URL,
        "entry": entry,
    });
    std::fs::write(pack_dir.join("installed.json"), serde_json::to_vec_pretty(&installed).unwrap()).unwrap();
    pack_dir
}

fn set_receipt_version(f: &Fx, side: &str, version: &str) {
    let mut receipt: serde_json::Value = serde_json::from_slice(&std::fs::read(f.game.join("kiln/.install.json")).unwrap()).unwrap();
    receipt["runtime"]["version"] = version.into();
    receipt["side"] = side.into();
    f.w("kiln/.install.json", serde_json::to_vec_pretty(&receipt).unwrap());
}

fn report_json_doc(r: &Report) -> serde_json::Value {
    serde_json::from_str(file(r, "report.json").expect("report.json")).expect("valid report.json")
}

#[test]
fn build_pack_27410447_on_33_5_repro_verified_client_pack() {
    let f = Fx::healthy("bp-27410447-335");
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    // 33.5 has no built-in record for client build 27410447.
    f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));
    let pack_id = "0.2.0-dev.33.5_27410447_20261215T010000Z";
    let created = "2026-12-15T01:00:00Z";
    write_installed_pack(&f, pack_id, &PackSpec::valid(pack_id, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1,
        "kiln": "0.2.0-dev.33.5",
        "pid": 412,
        "written": "2026-12-15T02:00:00Z",
        "side": "client",
        "exe": { "name": "enshrouded.exe", "sha256": sha, "verified": true },
        "policy": "ask",
        "hooks": true,
        "safeIdle": null,
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" },
        "chain": [],
        "plugins": [],
        "errors": [],
        "buildPack": {
            "id": pack_id,
            "created": created,
            "reason": format!("this Kiln has no record of this game build; build pack {pack_id} ({created}) has one"),
            "skipped": []
        }
    })).unwrap());
    f.w("kiln/logs/kiln.log", format!(
        "[I 02:00:00.000] [kiln] Kiln 0.2.0-dev.33.5+20261214.87bd73b starting (pid 412)\r\n\
         [I 02:00:00.020] [kiln] side: client\r\n\
         [I 02:00:00.040] [kiln] build pack: this Kiln has no record of this game build; build pack {pack_id} ({created}) has one\r\n\
         [I 02:00:00.080] [kiln] build {sha}: verified [client]\r\n\
         [I 02:00:00.100] [kiln] boot complete; handing control to the game\r\n"
    ));

    let mut input = f.input();
    input.install.as_mut().unwrap().build_id = Some("27410447".into());
    let r = build(&input);

    assert!(r.findings.iter().all(|x| x.id != "unknown-build"), "accepted pack must not warn unknown-build: {:?}", r.findings);
    assert!(r.summary.contains("Known to Kiln: yes") && r.summary.contains(pack_id), "summary must show verified pack source:\n{}", r.summary);
    assert!(!r.summary.contains("Known to Kiln: no"), "{}", r.summary);
    assert!(r.short.contains("27410447") && r.short.contains("known to Kiln: yes") && r.short.contains(pack_id), "{}", r.short);

    let doc = report_json_doc(&r);
    assert!(doc["findings"].as_array().unwrap().iter().all(|x| x["id"] != "unknown-build"), "{doc}");
    assert_eq!(doc["build"]["installed"]["side"], "client");
    assert_eq!(doc["build"]["installed"]["steamBuild"], "27410447");
    assert_eq!(doc["build"]["installed"]["exeSha256"], sha);
    assert_eq!(doc["build"]["installed"]["verified"], true);
    assert_eq!(doc["build"]["installed"]["source"], "pack");
    assert_eq!(doc["build"]["installed"]["packId"], pack_id);
    assert_eq!(doc["build"]["installed"]["packCreated"], created);
    assert_eq!(doc["build"]["lastStart"]["from"], "boot.json");
    assert_eq!(doc["build"]["lastStart"]["packId"], pack_id);
    assert_eq!(doc["build"]["lastStart"]["verified"], true);
    assert_eq!(doc["build"]["lastStart"]["matchesInstalled"], true);
    let rb = r.build.as_ref().expect("structured Report::build");
    let inst = rb.installed.as_ref().expect("installed build");
    assert_eq!((inst.side.as_str(), inst.verified, inst.source), ("client", true, BuildSource::Pack));
    assert_eq!(inst.pack_id.as_deref(), Some(pack_id));
    assert_eq!(inst.pack_created.as_deref(), Some(created));
    let last = rb.last_start.as_ref().expect("last_start build");
    assert!(last.matches_installed && last.differences.is_empty(), "{last:?}");
    assert!(!r.summary.contains("Build diff:"), "matching last start must not emit a diff:\n{}", r.summary);
}

#[test]
fn build_pack_filename_alone_cannot_establish_support() {
    let f = Fx::healthy("bp-filename-only");
    let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    let other = "f".repeat(64);
    let rec_path = format!("kiln/sigdb/builds/client/{sha}.json");

    for (label, body) in [
        ("missing sha256", r#"{"verified":true}"#.to_string()),
        ("wrong sha256", format!(r#"{{"sha256":"{other}","side":"client","verified":true}}"#)),
        ("wrong side", format!(r#"{{"sha256":"{sha}","side":"server","verified":true}}"#)),
        ("non-bool verified", format!(r#"{{"sha256":"{sha}","side":"client","verified":"yes"}}"#)),
        ("corrupt json", "{not json".to_string()),
    ] {
        f.w(&rec_path, body);
        let r = build(&f.input());
        assert!(r.findings.iter().any(|x| x.id == "unknown-build"), "{label}: expected unknown-build finding: {:?}", r.findings);
        assert!(!r.summary.contains("Known to Kiln: yes"), "{label}: summary wrongly says yes:\n{}", r.summary);
        assert!(r.short.contains("known to Kiln: no"), "{label}: short wrongly says verified:\n{}", r.short);
        let doc = report_json_doc(&r);
        assert_eq!(doc["build"]["installed"]["verified"], false, "{label}: {doc}");
        assert_eq!(doc["build"]["installed"]["source"], "none", "{label}: {doc}");
    }
    #[cfg(unix)]
    {
        let outside = f.root.join("outside-verified.json");
        std::fs::write(&outside, serde_json::json!({ "sha256": sha, "side": "client", "verified": true }).to_string()).unwrap();
        let rec_file = f.game.join(&rec_path);
        let _ = std::fs::remove_file(&rec_file);
        std::os::unix::fs::symlink(&outside, &rec_file).unwrap();
        let r = build(&f.input());
        assert!(r.findings.iter().any(|x| x.id == "unknown-build"), "symlink record must warn unknown-build: {:?}", r.findings);
        let doc = report_json_doc(&r);
        assert_eq!(doc["build"]["installed"]["verified"], false, "symlink record: {doc}");
        assert_eq!(doc["build"]["installed"]["source"], "none", "symlink record: {doc}");
    }
}

#[test]
fn build_pack_verified_builtin_wins_over_newer_pack() {
    let f = Fx::healthy("bp-builtin-wins");
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();

    // Verified built-in record alone.
    let r1 = build(&f.input());
    assert!(r1.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r1.findings);
    assert!(r1.summary.contains("Known to Kiln: yes (verified built-in build record)"), "{}", r1.summary);
    assert!(r1.short.contains("known to Kiln: yes (built-in)"), "{}", r1.short);
    let doc1 = report_json_doc(&r1);
    assert_eq!(doc1["build"]["installed"]["verified"], true);
    assert_eq!(doc1["build"]["installed"]["source"], "built-in");
    assert!(doc1["build"]["installed"].get("packId").is_none());

    // Even when a newer valid pack for the same exe is installed, a verified built-in record always wins.
    let pack_id = "0.2.0-dev.33.5_newer_20261215T010000Z";
    write_installed_pack(&f, pack_id, &PackSpec::valid(pack_id, "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
    let r2 = build(&f.input());
    assert!(r2.findings.iter().all(|x| x.id != "unknown-build"));
    assert!(r2.summary.contains("Known to Kiln: yes (verified built-in build record)"), "{}", r2.summary);
    assert!(!r2.short.contains(pack_id), "built-in must remain the selected source: {}", r2.short);
    let doc2 = report_json_doc(&r2);
    assert_eq!(doc2["build"]["installed"]["source"], "built-in");
    assert_eq!(doc2["build"]["installed"]["verified"], true);
    assert!(doc2["build"]["installed"].get("packId").is_none());

    // public_json keeps the exact public-post contract keys.
    let alone: serde_json::Value = serde_json::from_slice(&public_json(&r2)).unwrap();
    let mut keys: Vec<&str> = alone.as_object().unwrap().keys().map(String::as_str).collect();
    keys.sort();
    assert_eq!(keys, ["findings", "format", "tool", "versions"]);
}

#[test]
fn build_pack_precedence_unverified_builtin_and_multiple_packs() {
    let f = Fx::healthy("bp-precedence");
    let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    let rec_rel = format!("kiln/sigdb/builds/client/{sha}.json");
    f.w(&rec_rel, serde_json::json!({ "sha256": sha, "side": "client", "verified": false }).to_string());

    // Unverified built-in record with no pack.
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let r = build(&f.input());
    assert!(r.findings.iter().any(|x| x.id == "unknown-build"));
    assert!(r.summary.contains("Known to Kiln: no (built-in build record, not verified)"), "{}", r.summary);
    assert!(r.short.contains("known to Kiln: not verified (built-in)"), "{}", r.short);
    assert_eq!(report_json_doc(&r)["build"]["installed"]["source"], "built-in");
    assert_eq!(report_json_doc(&r)["build"]["installed"]["verified"], false);

    // Install a valid verified pack created 2026-12-15.
    let pack_a = "0.2.0-dev.33.5_a_20261215T010000Z";
    write_installed_pack(&f, pack_a, &PackSpec::valid(pack_a, "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));

    // Same day, later build stamp, or no build date: unverified built-in record does NOT yield.
    for ver in ["0.2.0-dev.33.5+20261215.87bd73b", "0.2.0-dev.33.5+20261216.87bd73b", "0.2.0-dev.33.5"] {
        set_receipt_version(&f, "client", ver);
        let r = build(&f.input());
        assert!(r.findings.iter().any(|x| x.id == "unknown-build"), "{ver}");
        assert_eq!(report_json_doc(&r)["build"]["installed"]["source"], "built-in", "{ver}");
        assert_eq!(report_json_doc(&r)["build"]["installed"]["verified"], false, "{ver}");
    }

    // Earlier build stamp (+20261214): later-day pack wins.
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let r = build(&f.input());
    assert!(r.findings.iter().all(|x| x.id != "unknown-build"));
    assert_eq!(report_json_doc(&r)["build"]["installed"]["source"], "pack");
    assert_eq!(report_json_doc(&r)["build"]["installed"]["packId"], pack_a);
    assert_eq!(report_json_doc(&r)["build"]["installed"]["verified"], true);

    // Multiple valid packs: newest created, then lexicographically largest id, wins.
    let pack_b = "0.2.0-dev.33.5_b_20261215T020000Z";
    let pack_c = "0.2.0-dev.33.5_c_20261215T020000Z";
    write_installed_pack(&f, pack_b, &PackSpec::valid(pack_b, "2026-12-15T02:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
    write_installed_pack(&f, pack_c, &PackSpec::valid(pack_c, "2026-12-15T02:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
    let r = build(&f.input());
    assert_eq!(report_json_doc(&r)["build"]["installed"]["packId"], pack_c);
    assert!(r.summary.contains(pack_c) && r.short.contains(pack_c), "{}\n{}", r.summary, r.short);

    // A valid active pack whose record says verified=false is selected as source=pack but still warns unknown-build.
    let _ = std::fs::remove_dir_all(f.game.join("kiln/packs"));
    f.rm(&rec_rel);
    let unv_pack = "0.2.0-dev.33.5_unv_20261215T030000Z";
    let mut spec = PackSpec::valid(unv_pack, "2026-12-15T03:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha);
    spec.record_json = serde_json::json!({ "sha256": sha, "side": "client", "record": 2, "verified": false });
    write_installed_pack(&f, unv_pack, &spec);
    let r = build(&f.input());
    assert!(r.findings.iter().any(|x| x.id == "unknown-build"));
    assert!(r.summary.contains("Known to Kiln: no (build pack") && r.summary.contains(unv_pack) && r.summary.contains("not verified"), "{}", r.summary);
    assert!(r.short.contains("not verified (build pack") && r.short.contains(unv_pack), "{}", r.short);
    let doc = report_json_doc(&r);
    assert_eq!(doc["build"]["installed"]["source"], "pack");
    assert_eq!(doc["build"]["installed"]["packId"], unv_pack);
    assert_eq!(doc["build"]["installed"]["verified"], false);

    // Even if kiln/sigdb/builds/client directory is absent completely, a valid pack still verifies the game.
    let _ = std::fs::remove_dir_all(f.game.join("kiln/sigdb/builds"));
    let _ = std::fs::remove_dir_all(f.game.join("kiln/packs"));
    write_installed_pack(&f, pack_a, &PackSpec::valid(pack_a, "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
    let r = build(&f.input());
    assert!(r.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r.findings);
    assert_eq!(report_json_doc(&r)["build"]["installed"]["source"], "pack");
    assert_eq!(report_json_doc(&r)["build"]["installed"]["verified"], true);
}

#[test]
fn build_pack_rejected_and_foreign_packs_stay_unverified() {
    let assert_rejected = |label: &str, f: &Fx| {
        let r = build(&f.input());
        assert!(r.findings.iter().any(|x| x.id == "unknown-build"), "{label}: expected unknown-build, got {:?}", r.findings);
        assert!(r.summary.contains("Known to Kiln: no"), "{label}:\n{}", r.summary);
        assert!(r.short.contains("known to Kiln: no"), "{label}:\n{}", r.short);
        let doc = report_json_doc(&r);
        assert_eq!(doc["build"]["installed"]["verified"], false, "{label}: {doc}");
        assert_eq!(doc["build"]["installed"]["source"], "none", "{label}: {doc}");
    };

    let make = |name: &str| -> (Fx, String) {
        let f = Fx::healthy(name);
        set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
        let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
        f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));
        (f, sha)
    };
    let pid = "0.2.0-dev.33.5_27410447_20261215T010000Z";
    let created = "2026-12-15T01:00:00Z";

    // 1. Foreign pack without installed.json (manual drop).
    {
        let (f, sha) = make("bp-rej-no-inst");
        let dir = write_installed_pack(&f, pid, &PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        std::fs::remove_file(dir.join("installed.json")).unwrap();
        assert_rejected("no installed.json", &f);
    }
    // 2. Withdrawn pack.
    {
        let (f, sha) = make("bp-rej-withdrawn");
        let mut s = PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha);
        s.withdrawn = true;
        s.withdrawn_reason = "withdrawn due to wrong offsets";
        write_installed_pack(&f, pid, &s);
        assert_rejected("withdrawn", &f);
    }
    // 3. Renamed folder (folder name != entry.id).
    {
        let (f, sha) = make("bp-rej-renamed");
        write_installed_pack(&f, "renamed-folder", &PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        assert_rejected("renamed folder", &f);
    }
    // 4. Incompatible Kiln version range.
    {
        let (f, sha) = make("bp-rej-kiln-ver");
        write_installed_pack(&f, pid, &PackSpec::valid(pid, created, "0.2.0-dev.33.4", "0.2.0-dev.33.4", "client", &sha));
        assert_rejected("wrong kiln range", &f);
    }
    // 5. Tampered kiln-pack.json (breaks manifest_sha256).
    {
        let (f, sha) = make("bp-rej-manifest");
        let dir = write_installed_pack(&f, pid, &PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        let mut m = std::fs::read_to_string(dir.join("kiln-pack.json")).unwrap();
        m.push(' ');
        std::fs::write(dir.join("kiln-pack.json"), m).unwrap();
        assert_rejected("tampered manifest", &f);
    }
    // 6. Foreign pack whose installed.json hashes a spoiled kiln-pack.json (format 2 / missing build).
    {
        let (f, sha) = make("bp-rej-manifest-fields");
        let dir = write_installed_pack(&f, pid, &PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        let mut m: serde_json::Value = serde_json::from_slice(&std::fs::read(dir.join("kiln-pack.json")).unwrap()).unwrap();
        m["builds"] = serde_json::json!([]);
        let mbytes = serde_json::to_vec(&m).unwrap();
        std::fs::write(dir.join("kiln-pack.json"), &mbytes).unwrap();
        let mut inst: serde_json::Value = serde_json::from_slice(&std::fs::read(dir.join("installed.json")).unwrap()).unwrap();
        inst["entry"]["manifest_sha256"] = crate::hash::sha256_hex(&mbytes).into();
        std::fs::write(dir.join("installed.json"), serde_json::to_vec(&inst).unwrap()).unwrap();
        assert_rejected("manifest omits build", &f);
    }
    // 7. Tampered build record file inside pack.
    {
        let (f, sha) = make("bp-rej-tampered-rec");
        let dir = write_installed_pack(&f, pid, &PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        std::fs::write(
            dir.join(format!("sigdb/builds/client/{sha}.json")),
            serde_json::json!({ "sha256": sha, "side": "client", "verified": true, "note": "tampered" }).to_string(),
        ).unwrap();
        assert_rejected("tampered record", &f);
    }
    // 8. Missing listed overlay file.
    {
        let (f, sha) = make("bp-rej-missing-overlay");
        let dir = write_installed_pack(&f, pid, &PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        std::fs::remove_file(dir.join("sigdb/overlay/client.json")).unwrap();
        assert_rejected("missing overlay", &f);
    }
    // 9. Unlisted overlay file dropped in pack.
    {
        let (f, sha) = make("bp-rej-unlisted-overlay");
        let mut s = PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha);
        s.overlay_json = None;
        let dir = write_installed_pack(&f, pid, &s);
        std::fs::create_dir_all(dir.join("sigdb/overlay")).unwrap();
        std::fs::write(dir.join("sigdb/overlay/client.json"), r#"{"format":1,"overlay":1,"side":"client"}"#).unwrap();
        assert_rejected("unlisted overlay", &f);
    }
    // 10. Unlisted engine profile dropped in pack.
    {
        let (f, sha) = make("bp-rej-unlisted-engine");
        let dir = write_installed_pack(&f, pid, &PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        std::fs::create_dir_all(dir.join("sigdb/engine/client")).unwrap();
        std::fs::write(dir.join("sigdb/engine/client/27410447.json"), "{}").unwrap();
        assert_rejected("unlisted engine profile", &f);
    }
    // 11. Regmap with markedLocally (rejected by packs.cpp) + fallback to older valid pack.
    {
        let (f, sha) = make("bp-rej-regmap-local");
        let mut bad = PackSpec::valid("pack-newer-bad", "2026-12-15T02:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha);
        bad.regmap_json = Some(serde_json::json!({
            "regmap": 1, "side": "client", "exeSha256": sha, "verified": true, "provenBy": "lab", "markedLocally": true
        }));
        write_installed_pack(&f, "pack-newer-bad", &bad);
        assert_rejected("regmap markedLocally", &f);
        // Adding a valid older pack lets the valid older pack be selected instead of the spoiled newer pack.
        let good = PackSpec::valid("pack-older-good", "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha);
        write_installed_pack(&f, "pack-older-good", &good);
        let r = build(&f.input());
        assert!(r.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r.findings);
        assert_eq!(report_json_doc(&r)["build"]["installed"]["packId"], "pack-older-good");
    }
    // 12. Duplicate JSON keys inside pack record (rejected by packs.cpp parse_unique).
    {
        let (f, sha) = make("bp-rej-dup-keys");
        let dir = write_installed_pack(&f, pid, &PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        let dup = format!(r#"{{"sha256":"{sha}","side":"client","verified":false,"verified":true}}"#);
        let rec_rel = format!("sigdb/builds/client/{sha}.json");
        std::fs::write(dir.join(&rec_rel), dup.as_bytes()).unwrap();
        // Re-hash manifest & installed.json so only duplicate JSON keys trigger rejection.
        let mut m: serde_json::Value = serde_json::from_slice(&std::fs::read(dir.join("kiln-pack.json")).unwrap()).unwrap();
        for item in m["files"].as_array_mut().unwrap() {
            if item["path"] == rec_rel {
                item["sha256"] = crate::hash::sha256_hex(dup.as_bytes()).into();
                item["size"] = (dup.len() as u64).into();
            }
        }
        let mbytes = serde_json::to_vec(&m).unwrap();
        std::fs::write(dir.join("kiln-pack.json"), &mbytes).unwrap();
        let mut inst: serde_json::Value = serde_json::from_slice(&std::fs::read(dir.join("installed.json")).unwrap()).unwrap();
        inst["entry"]["manifest_sha256"] = crate::hash::sha256_hex(&mbytes).into();
        std::fs::write(dir.join("installed.json"), serde_json::to_vec(&inst).unwrap()).unwrap();
        assert_rejected("duplicate keys in pack record", &f);
    }
    // 13. Pack for a different exe hash.
    {
        let (f, _sha) = make("bp-rej-other-exe");
        let other = "c".repeat(64);
        write_installed_pack(&f, pid, &PackSpec::valid(pid, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &other));
        assert_rejected("other exe hash", &f);
    }
}

#[test]
fn build_pack_client_server_separation_and_server_pack() {
    // Dedicated server folder (tested both with GameInstall::Server and game_dir-only).
    let f = Fx::healthy("bp-server-side");
    f.rm("enshrouded.exe");
    f.w("enshrouded_server.exe", b"MZ server build bytes");
    set_receipt_version(&f, "server", "0.2.0-dev.33.5+20261214.87bd73b");
    let (srv_sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded_server.exe")).unwrap();
    // Put BOTH a verified client built-in record AND a valid client pack for the exact same sha256!
    f.w(
        &format!("kiln/sigdb/builds/client/{srv_sha}.json"),
        serde_json::json!({ "sha256": srv_sha, "side": "client", "verified": true }).to_string(),
    );
    let client_pack = "0.2.0-dev.33.5_client_only_20261215T010000Z";
    write_installed_pack(&f, client_pack, &PackSpec::valid(client_pack, "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &srv_sha));

    let mut srv_input = f.input();
    let mut srv_inst = f.install(Platform::Windows);
    srv_inst.kind = GameKind::Server;
    srv_inst.exe = "enshrouded_server.exe".into();
    srv_inst.app_id = crate::SERVER_APP_ID;
    srv_inst.build_id = Some("27410999".into());
    srv_input.install = Some(srv_inst);

    let r_mismatch = build(&srv_input);
    assert!(r_mismatch.findings.iter().any(|x| x.id == "unknown-build"), "client pack must not verify server: {:?}", r_mismatch.findings);
    let doc_m = report_json_doc(&r_mismatch);
    assert_eq!(doc_m["build"]["installed"]["side"], "server");
    assert_eq!(doc_m["build"]["installed"]["verified"], false);
    assert_eq!(doc_m["build"]["installed"]["source"], "none");

    // Now install a valid server pack for srv_sha: both GameInstall and game_dir-only accept it.
    let srv_pack = "0.2.0-dev.33.5_srv_27410999_20261215T020000Z";
    write_installed_pack(&f, srv_pack, &PackSpec::valid(srv_pack, "2026-12-15T02:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "server", &srv_sha));
    let r_srv = build(&srv_input);
    assert!(r_srv.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r_srv.findings);
    assert!(r_srv.summary.contains("Known to Kiln: yes") && r_srv.summary.contains(srv_pack), "{}", r_srv.summary);
    assert!(r_srv.short.contains("Game: server") && r_srv.short.contains("known to Kiln: yes") && r_srv.short.contains(srv_pack), "{}", r_srv.short);
    assert_eq!(report_json_doc(&r_srv)["build"]["installed"]["source"], "pack");
    assert_eq!(report_json_doc(&r_srv)["build"]["installed"]["packId"], srv_pack);

    let dir_only = ReportInput {
        game_dir: Some(f.game.clone()),
        dirs: Some(DataDirs::at(f.root.join("data"))),
        tool: "kilnctl test".into(),
        roots: Some(Vec::new()),
        redactor: Some(red(&f.root)),
        ..Default::default()
    };
    let r_dir = build(&dir_only);
    assert!(r_dir.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r_dir.findings);
    assert_eq!(report_json_doc(&r_dir)["build"]["installed"]["side"], "server");
    assert_eq!(report_json_doc(&r_dir)["build"]["installed"]["packId"], srv_pack);

    // Reverse check: a verified server built-in record + server pack must NOT verify a client with the same sha256.
    let fc = Fx::healthy("bp-client-vs-server");
    set_receipt_version(&fc, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let (cli_sha, _) = crate::hash::sha256_file(&fc.game.join("enshrouded.exe")).unwrap();
    fc.rm(&format!("kiln/sigdb/builds/client/{cli_sha}.json"));
    fc.w(
        &format!("kiln/sigdb/builds/server/{cli_sha}.json"),
        serde_json::json!({ "sha256": cli_sha, "side": "server", "verified": true }).to_string(),
    );
    write_installed_pack(&fc, srv_pack, &PackSpec::valid(srv_pack, "2026-12-15T02:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "server", &cli_sha));
    let r_cli = build(&fc.input());
    assert!(r_cli.findings.iter().any(|x| x.id == "unknown-build"), "server pack must not verify client: {:?}", r_cli.findings);
    assert_eq!(report_json_doc(&r_cli)["build"]["installed"]["side"], "client");
    assert_eq!(report_json_doc(&r_cli)["build"]["installed"]["verified"], false);
    assert_eq!(report_json_doc(&r_cli)["build"]["installed"]["source"], "none");
}

#[test]
fn build_pack_stale_logs_and_boot_kept_distinct_from_installed() {
    let f = Fx::healthy("bp-stale-evidence");
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));

    // Case A: stale unverified boot.json + stale kiln.log from BEFORE the pack was installed.
    let pack_id = "0.2.0-dev.33.5_27410447_20261215T010000Z";
    let created = "2026-12-15T01:00:00Z";
    write_installed_pack(&f, pack_id, &PackSpec::valid(pack_id, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 412, "written": "2026-12-14T23:00:00Z", "side": "client",
        "exe": { "name": "enshrouded.exe", "sha256": sha, "verified": false },
        "policy": "verified-only", "hooks": false,
        "safeIdle": format!("build {sha} is not verified (no build record) and policy is verified-only"),
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": [],
        "buildPack": { "id": null, "created": null, "reason": "no build packs are installed", "skipped": [] }
    })).unwrap());
    f.w("kiln/logs/kiln.log", format!(
        "[I 23:00:00.000] [kiln] Kiln 0.2.0-dev.33.5+20261214.87bd73b starting (pid 412)\r\n\
         [W 23:00:00.050] [kiln] safe idle: build {sha} is not verified (no build record) and policy is verified-only; the game runs without mods\r\n"
    ));
    let r_a = build(&f.input());
    assert!(r_a.findings.iter().all(|x| x.id != "unknown-build"), "installed pack overrides stale boot: {:?}", r_a.findings);
    assert!(r_a.summary.contains("Known to Kiln: yes") && r_a.summary.contains(pack_id), "{}", r_a.summary);
    assert!(r_a.summary.contains("Build diff:") && r_a.summary.contains("differs from installed game"), "{}", r_a.summary);
    let doc_a = report_json_doc(&r_a);
    assert_eq!(doc_a["build"]["installed"]["verified"], true);
    assert_eq!(doc_a["build"]["installed"]["source"], "pack");
    assert_eq!(doc_a["build"]["installed"]["packId"], pack_id);
    assert_eq!(doc_a["build"]["lastStart"]["from"], "boot.json");
    assert_eq!(doc_a["build"]["lastStart"]["verified"], false);
    assert!(doc_a["build"]["lastStart"].get("packId").is_none());
    assert_eq!(doc_a["build"]["lastStart"]["matchesInstalled"], false);
    assert!(!doc_a["build"]["lastStart"]["differences"].as_array().unwrap().is_empty());

    // Case B: stale verified boot.json from an OLDER exe/pack after the exe updated to a new unverified build.
    let old_sha = sha.clone();
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 412, "written": "2026-12-15T02:00:00Z", "side": "client",
        "exe": { "name": "enshrouded.exe", "sha256": old_sha, "verified": true },
        "policy": "ask", "hooks": true, "safeIdle": null,
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": [],
        "buildPack": { "id": pack_id, "created": created, "reason": "older run accepted pack", "skipped": [] }
    })).unwrap());
    f.w("enshrouded.exe", b"MZ brand new game update exe");
    let (new_sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    let r_b = build(&f.input());
    assert!(finding(&r_b, "unknown-build").text.starts_with(&crate::direct::unknown_build_sentence(&new_sha[..8])));
    assert!(r_b.summary.contains("Known to Kiln: no (no build record)"), "{}", r_b.summary);
    assert!(r_b.summary.contains("Build diff:") && r_b.summary.contains(&old_sha[..8]) && r_b.summary.contains(&new_sha[..8]), "{}", r_b.summary);
    let doc_b = report_json_doc(&r_b);
    assert_eq!(doc_b["build"]["installed"]["exeSha256"], new_sha);
    assert_eq!(doc_b["build"]["installed"]["verified"], false);
    assert_eq!(doc_b["build"]["installed"]["source"], "none");
    assert_eq!(doc_b["build"]["lastStart"]["exeSha256"], old_sha);
    assert_eq!(doc_b["build"]["lastStart"]["verified"], true);
    assert_eq!(doc_b["build"]["lastStart"]["packId"], pack_id);
    assert_eq!(doc_b["build"]["lastStart"]["matchesInstalled"], false);

    // Case C: no boot.json, kiln.log has TWO boots (older verified pack boot, newer unverified boot); installed now has a valid pack for new_sha.
    f.rm("kiln/state/boot.json");
    let new_pack = "0.2.0-dev.33.5_new_20261215T040000Z";
    write_installed_pack(&f, new_pack, &PackSpec::valid(new_pack, "2026-12-15T04:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &new_sha));
    f.w("kiln/logs/kiln.log", format!(
        "[I 01:00:00.000] [kiln] Kiln 0.2.0-dev.33.5+20261214.87bd73b starting (pid 100)\r\n\
         [I 01:00:00.020] [kiln] build pack: this Kiln has no record of this game build; build pack {pack_id} ({created}) has one\r\n\
         [I 01:00:00.040] [kiln] build {old_sha}: verified [client]\r\n\
         [I 03:00:00.000] [kiln] Kiln 0.2.0-dev.33.5+20261214.87bd73b starting (pid 200)\r\n\
         [I 03:00:00.020] [kiln] build pack: none (no installed build pack is for this game build and this Kiln)\r\n\
         [I 03:00:00.040] [kiln] build {new_sha}: UNVERIFIED (the player chose to continue) [client]\r\n"
    ));
    let r_c = build(&f.input());
    assert!(r_c.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r_c.findings);
    let doc_c = report_json_doc(&r_c);
    assert_eq!(doc_c["build"]["installed"]["packId"], new_pack);
    assert_eq!(doc_c["build"]["installed"]["verified"], true);
    assert_eq!(doc_c["build"]["lastStart"]["from"], "kiln.log");
    assert_eq!(doc_c["build"]["lastStart"]["exeSha256"], new_sha);
    assert_eq!(doc_c["build"]["lastStart"]["verified"], false);
    assert!(doc_c["build"]["lastStart"].get("packId").is_none());
    assert_eq!(doc_c["build"]["lastStart"]["matchesInstalled"], false);

    // Case D: boot.json from server side while installed game is client side.
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 200, "written": "2026-12-15T05:00:00Z", "side": "server",
        "exe": { "name": "enshrouded_server.exe", "sha256": new_sha, "verified": true },
        "policy": "ask", "hooks": true, "safeIdle": null,
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": [],
        "buildPack": { "id": null, "created": null, "reason": "", "skipped": [] }
    })).unwrap());
    let r_d = build(&f.input());
    let doc_d = report_json_doc(&r_d);
    assert_eq!(doc_d["build"]["installed"]["side"], "client");
    assert_eq!(doc_d["build"]["lastStart"]["side"], "server");
    assert_eq!(doc_d["build"]["lastStart"]["matchesInstalled"], false);
    assert!(r_d.summary.contains("last start was server, installed game is client"), "{}", r_d.summary);

    // Case E: stale boot.json (pid 100, verified with old pack) while kiln.log is from a newer pid 300 (unverified,
    // no pack) -> lastStart reads kiln.log (not stale boot.json) while installed build still reports the valid new pack.
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 100, "written": "2026-12-15T01:00:00Z", "side": "client",
        "exe": { "name": "enshrouded.exe", "sha256": old_sha, "verified": true },
        "policy": "ask", "hooks": true, "safeIdle": null,
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": [],
        "buildPack": { "id": pack_id, "created": "2026-12-14T22:00:00Z", "reason": "older run", "skipped": [] }
    })).unwrap());
    f.w("kiln/logs/kiln.log", format!(
        "[I 06:00:00.000] [kiln] Kiln 0.2.0-dev.33.5 starting (pid 300)\r\n\
         [I 06:00:00.010] [kiln] side: client (exe)\r\n\
         [I 06:00:00.020] [kiln] build pack: none (no installed build pack is for this game build and this Kiln)\r\n\
         [W 06:00:00.040] [kiln] safe idle: build {new_sha} is not verified (no build record) and the player declined to continue with mods; the game runs without mods\r\n"
    ));
    let r_e = build(&f.input());
    assert!(r_e.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r_e.findings);
    let doc_e = report_json_doc(&r_e);
    assert_eq!(doc_e["build"]["installed"]["packId"], new_pack);
    assert_eq!(doc_e["build"]["installed"]["verified"], true);
    assert_eq!(doc_e["build"]["lastStart"]["from"], "kiln.log");
    assert_eq!(doc_e["build"]["lastStart"]["exeSha256"], new_sha);
    assert_eq!(doc_e["build"]["lastStart"]["verified"], false);
    assert!(doc_e["build"]["lastStart"].get("packId").is_none());
    assert_eq!(doc_e["build"]["lastStart"]["matchesInstalled"], false);
    assert!(r_e.summary.contains("kiln.log pack: none"), "{}", r_e.summary);
    assert!(r_e.summary.contains("Build diff:    last start (kiln.log) differs from installed game:"), "{}", r_e.summary);
}

#[test]
fn build_pack_no_pack_missing_files_and_read_only() {
    let snapshot_tree = |root: &Path| -> std::collections::BTreeMap<PathBuf, (u64, String)> {
        let mut out = std::collections::BTreeMap::new();
        let mut stack = vec![root.to_path_buf()];
        while let Some(d) = stack.pop() {
            for e in std::fs::read_dir(&d).into_iter().flatten().flatten() {
                let p = e.path();
                if p.is_dir() {
                    stack.push(p);
                } else {
                    let (sha, size) = crate::hash::sha256_file(&p).unwrap();
                    out.insert(p.strip_prefix(root).unwrap().to_path_buf(), (size, sha));
                }
            }
        }
        out
    };

    // No packs directory + no built-in record -> regression check for unknown-build warning + read-only guarantee.
    let f = Fx::healthy("bp-no-pack-ro");
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));
    let before = snapshot_tree(&f.game);
    let r = build(&f.input());
    assert_eq!(snapshot_tree(&f.game), before, "report::build must be strictly read-only");
    assert_eq!(finding(&r, "unknown-build").text, crate::direct::unknown_build_sentence(&sha[..8]));
    assert!(r.summary.contains("Known to Kiln: no (no build record)"), "{}", r.summary);
    assert!(r.short.contains("known to Kiln: no"), "{}", r.short);
    assert_eq!(report_json_doc(&r)["build"]["installed"]["source"], "none");
    assert_eq!(report_json_doc(&r)["build"]["installed"]["verified"], false);

    // Valid pack installed, then install receipt removed -> fail closed (pack not trusted without receipt).
    let pack_id = "0.2.0-dev.33.5_27410447_20261215T010000Z";
    write_installed_pack(&f, pack_id, &PackSpec::valid(pack_id, "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
    f.rm("kiln/.install.json");
    let before2 = snapshot_tree(&f.game);
    let r_no_receipt = build(&f.input());
    assert_eq!(snapshot_tree(&f.game), before2, "report::build must stay read-only with pack");
    assert_eq!(report_json_doc(&r_no_receipt)["build"]["installed"]["verified"], false);
    assert_eq!(report_json_doc(&r_no_receipt)["build"]["installed"]["source"], "none");
    assert!(!r_no_receipt.summary.contains("Known to Kiln: yes"), "{}", r_no_receipt.summary);

    // Missing executable -> error recorded, installed build absent, short says '?'.
    f.rm("enshrouded.exe");
    let r_no_exe = build(&f.input());
    assert!(r_no_exe.errors.iter().any(|e| e.contains("enshrouded.exe")), "{:?}", r_no_exe.errors);
    assert!(r_no_exe.short.contains("known to Kiln: ?"), "{}", r_no_exe.short);
    assert!(report_json_doc(&r_no_exe)["build"].get("installed").is_none());
}

#[test]
fn build_pack_27410447_on_33_5_doctor_and_report_agree() {
    let f = Fx::healthy("bp-doctor-27410447");
    let kiln_ver = "0.2.0-dev.33.5+20261214.87bd73b";
    set_receipt_version(&f, "client", kiln_ver);
    let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));

    let pack_id = "0.2.0-dev.33.5_27410447_20261215T010000Z";
    let created = "2026-12-15T01:00:00Z";
    let mut spec = PackSpec::valid(pack_id, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha);
    spec.engine_profile = Some((
        "27410447",
        serde_json::json!({
            "schemaVersion": 2,
            "id": "client-27410447",
            "target": "enshrouded.exe",
            "image": { "sha256": sha, "timestamp": 1765760000u64, "size": 60000000u64 },
            "provenance": { "status": "read-validated" }
        }),
    ));
    write_installed_pack(&f, pack_id, &spec);
    // Land the pack's engine profile into kiln/sigdb/engine/client/27410447.json as sync does, and confirm standing_in accepts it.
    let landed_lines = crate::buildpacks::land(&f.game, "client", &sha, kiln_ver);
    assert!(landed_lines.iter().any(|l| l.contains("landed")), "{landed_lines:?}");
    assert!(crate::buildpacks::standing_in(&f.game, "client", &sha, kiln_ver).is_some_and(|(e, v)| e.id == pack_id && v));

    let dirs = DataDirs::at(f.root.join("data"));
    let mut inst = f.install(Platform::Windows);
    inst.build_id = Some("27410447".into());
    let scan = crate::doctor::scan(&crate::doctor::ScanInput {
        dirs: &dirs,
        install: &inst,
        roots: Some(&[]),
        install_state: None,
        steam_prefers_system32: None,
    });
    // Kiln Doctor must report no false findings (no kiln-files, no unlisted-mods, no unknown-build) for an accepted + landed build pack.
    assert!(scan.findings.is_empty(), "doctor must not flag an accepted build pack: {:?}", scan.findings);
    assert!(crate::doctor::report_finding(&scan).is_none());
    assert!(crate::doctor::report_game_data(&scan).is_none());

    // Mirror launcher's report_input_from_snap: feed Doctor's findings into the support report.
    let mut input = f.input();
    input.install = Some(inst);
    input.findings.extend(crate::doctor::report_game_data(&scan));
    input.findings.extend(crate::doctor::report_finding(&scan));
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 412, "written": "2026-12-15T02:00:00Z", "side": "client",
        "exe": { "name": "enshrouded.exe", "sha256": sha, "verified": true },
        "policy": "ask", "hooks": true, "safeIdle": null,
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": [],
        "buildPack": { "id": pack_id, "created": created, "reason": "pack accepted", "skipped": [] }
    })).unwrap());
    let r = build(&input);
    assert_eq!(ids(&r), Vec::<&str>::new(), "doctor + report should be clean:\n{}", r.summary);
    assert!(r.findings.iter().all(|x| x.id != "unknown-build" && x.id != "doctor-offers" && x.id != "files-changed" && x.id != "files-missing"));
    assert!(r.summary.contains("Known to Kiln: yes") && r.summary.contains(pack_id), "{}", r.summary);
    let doc = report_json_doc(&r);
    assert_eq!(doc["build"]["installed"]["source"], "pack");
    assert_eq!(doc["build"]["installed"]["packId"], pack_id);
    assert_eq!(doc["build"]["installed"]["verified"], true);
    assert_eq!(doc["build"]["lastStart"]["matchesInstalled"], true);
}

#[test]
fn build_pack_runtime_parity_stamp_cap_overlay_remove_and_unlisted_regmap() {
    // 1. Stamp without `.git` ("+YYYYMMDD") must NOT yield an unverified built-in record (packs.cpp::stamp_day requires "+YYYYMMDD.").
    {
        let f = Fx::healthy("bp-stamp-dot");
        let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
        f.w(
            &format!("kiln/sigdb/builds/client/{sha}.json"),
            serde_json::json!({ "sha256": sha, "side": "client", "verified": false }).to_string(),
        );
        let pid = "0.2.0-dev.33.5_stamp_20261215T010000Z";
        write_installed_pack(&f, pid, &PackSpec::valid(pid, "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214");
        let r_nodot = build(&f.input());
        assert!(r_nodot.findings.iter().any(|x| x.id == "unknown-build"));
        assert_eq!(report_json_doc(&r_nodot)["build"]["installed"]["source"], "built-in");
        assert_eq!(report_json_doc(&r_nodot)["build"]["installed"]["verified"], false);
        set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
        let r_dot = build(&f.input());
        assert!(r_dot.findings.iter().all(|x| x.id != "unknown-build"));
        assert_eq!(report_json_doc(&r_dot)["build"]["installed"]["source"], "pack");
        assert_eq!(report_json_doc(&r_dot)["build"]["installed"]["packId"], pid);
    }

    // 2. Overlay "remove" section validation (sigdb.cpp::load_overlay) and unlisted regmap rejection.
    {
        let f = Fx::healthy("bp-overlay-remove-regmap");
        set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
        let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
        f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));

        for (i, bad_remove) in [
            serde_json::json!(["symbols"]),
            serde_json::json!({ "bogus": ["Foo"] }),
            serde_json::json!({ "symbols": [123] }),
        ]
        .into_iter()
        .enumerate()
        {
            let _ = std::fs::remove_dir_all(f.game.join("kiln/packs"));
            let pid = format!("pack-bad-rm-{i}");
            let mut s = PackSpec::valid(&pid, "2026-12-15T02:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha);
            s.overlay_json = Some(serde_json::json!({ "format": 1, "overlay": 1, "side": "client", "remove": bad_remove }));
            write_installed_pack(&f, &pid, &s);
            let r = build(&f.input());
            assert!(r.findings.iter().any(|x| x.id == "unknown-build"), "case {i}");
            assert_eq!(report_json_doc(&r)["build"]["installed"]["source"], "none", "case {i}");
        }

        // Valid overlay "remove" passes, while an unlisted regmap file dropped on disk rejects the pack.
        let _ = std::fs::remove_dir_all(f.game.join("kiln/packs"));
        let good_id = "pack-good-rm";
        let mut good = PackSpec::valid(good_id, "2026-12-15T03:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha);
        good.regmap_json = None;
        good.overlay_json = Some(serde_json::json!({
            "format": 1, "overlay": 1, "side": "client",
            "remove": { "symbols": ["OldSym"], "features": ["old.feat"] }
        }));
        let dir = write_installed_pack(&f, good_id, &good);
        let r_ok = build(&f.input());
        assert!(r_ok.findings.iter().all(|x| x.id != "unknown-build"));
        assert_eq!(report_json_doc(&r_ok)["build"]["installed"]["packId"], good_id);

        std::fs::create_dir_all(dir.join("regmap/client")).unwrap();
        std::fs::write(dir.join(format!("regmap/client/{sha}.json")), "{}").unwrap();
        let r_unlisted = build(&f.input());
        assert!(r_unlisted.findings.iter().any(|x| x.id == "unknown-build"));
        assert_eq!(report_json_doc(&r_unlisted)["build"]["installed"]["source"], "none");
    }

    // 3. 64-folder scan cap (packs.cpp kFoldersMax = 64), ignoring dot-folders and plain files before the cap.
    {
        let f = Fx::healthy("bp-64-cap");
        set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
        let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
        f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));
        let packs_root = f.game.join("kiln/packs");
        std::fs::create_dir_all(packs_root.join(".tmp-work")).unwrap();
        std::fs::create_dir_all(packs_root.join(".old-work")).unwrap();
        std::fs::write(packs_root.join("README.txt"), "not a dir").unwrap();
        std::fs::write(packs_root.join(".sync.json"), "{}").unwrap();
        for i in 0..64 {
            std::fs::create_dir_all(packs_root.join(format!("f-{i:02}"))).unwrap();
        }
        let outside_id = "zz-65th-pack";
        write_installed_pack(&f, outside_id, &PackSpec::valid(outside_id, "2026-12-15T05:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        let r_out = build(&f.input());
        assert!(r_out.findings.iter().any(|x| x.id == "unknown-build"), "65th folder must not be scanned");
        assert_eq!(report_json_doc(&r_out)["build"]["installed"]["source"], "none");

        // Replacing f-63 (the 64th real dir) with a valid pack must be found because dot-folders/files do not consume the cap.
        std::fs::remove_dir_all(packs_root.join("f-63")).unwrap();
        write_installed_pack(&f, "f-63", &PackSpec::valid("f-63", "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        let r_in = build(&f.input());
        assert!(r_in.findings.iter().all(|x| x.id != "unknown-build"), "64th real dir must be scanned");
        assert_eq!(report_json_doc(&r_in)["build"]["installed"]["packId"], "f-63");
    }
}

#[test]
fn build_pack_mixed_install_and_multi_side_pack() {
    let f = Fx::healthy("bp-mixed-multiside");
    f.w("enshrouded_server.exe", b"MZ dedicated server bytes");
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let (cli_sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    let (srv_sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded_server.exe")).unwrap();
    f.rm(&format!("kiln/sigdb/builds/client/{cli_sha}.json"));

    // Corrupt built-in client record yields to a later-day pack, not a same-day pack (packs_test.cpp parity).
    f.w(&format!("kiln/sigdb/builds/client/{cli_sha}.json"), "{corrupt");

    // Multi-side pack covering BOTH client and server exes, sitting beside withdrawn/wrong-kiln/.tmp folders.
    let multi_id = "0.2.0-dev.33.5_both_20261215T010000Z";
    let created = "2026-12-15T01:00:00Z";
    let pack_dir = f.game.join("kiln/packs").join(multi_id);
    let files: Vec<(String, Vec<u8>)> = vec![
        (format!("sigdb/builds/client/{cli_sha}.json"), serde_json::to_vec(&serde_json::json!({"sha256": cli_sha, "side": "client", "verified": true})).unwrap()),
        (format!("sigdb/builds/server/{srv_sha}.json"), serde_json::to_vec(&serde_json::json!({"sha256": srv_sha, "side": "server", "verified": true})).unwrap()),
        ("sigdb/overlay/client.json".into(), serde_json::to_vec(&serde_json::json!({"format": 1, "overlay": 1, "side": "client"})).unwrap()),
        ("sigdb/overlay/server.json".into(), serde_json::to_vec(&serde_json::json!({"format": 1, "overlay": 1, "side": "server"})).unwrap()),
        (format!("regmap/client/{cli_sha}.json"), serde_json::to_vec(&serde_json::json!({"regmap": 1, "side": "client", "exeSha256": cli_sha, "verified": true})).unwrap()),
        (format!("regmap/server/{srv_sha}.json"), serde_json::to_vec(&serde_json::json!({"regmap": 1, "side": "server", "exeSha256": srv_sha, "verified": true})).unwrap()),
    ];
    for (rel, bytes) in &files {
        let p = pack_dir.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, bytes).unwrap();
    }
    let listed: Vec<serde_json::Value> = files.iter().map(|(rel, b)| serde_json::json!({"path": rel, "sha256": crate::hash::sha256_hex(b), "size": b.len()})).collect();
    let manifest = serde_json::to_vec(&serde_json::json!({
        "format": 1, "id": multi_id, "created": created,
        "kiln": { "min": "0.2.0-dev.33.5", "max": "0.2.0-dev.33.5" },
        "builds": [
            { "side": "client", "sha256": cli_sha, "verified": true },
            { "side": "server", "sha256": srv_sha, "verified": true }
        ],
        "files": listed,
    })).unwrap();
    std::fs::write(pack_dir.join("kiln-pack.json"), &manifest).unwrap();
    std::fs::write(pack_dir.join("installed.json"), serde_json::to_vec(&serde_json::json!({
        "format": 1, "installed": created, "index": crate::buildpacks::INDEX_URL,
        "entry": {
            "id": multi_id, "file": format!("{multi_id}.zip"), "sha256": "1".repeat(64), "size": 1024,
            "manifest_sha256": crate::hash::sha256_hex(&manifest), "created": created,
            "kiln": { "min": "0.2.0-dev.33.5", "max": "0.2.0-dev.33.5" },
            "builds": [{ "side": "client", "sha256": cli_sha }, { "side": "server", "sha256": srv_sha }],
            "withdrawn": false, "reason": ""
        }
    })).unwrap()).unwrap();

    // Add newer withdrawn & wrong-kiln packs plus .tmp work folder alongside.
    std::fs::create_dir_all(f.game.join("kiln/packs/.tmp-other")).unwrap();
    let mut wd = PackSpec::valid("pack-withdrawn", "2026-12-15T09:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &cli_sha);
    wd.withdrawn = true;
    wd.withdrawn_reason = "pulled";
    write_installed_pack(&f, "pack-withdrawn", &wd);
    write_installed_pack(&f, "pack-other-kiln", &PackSpec::valid("pack-other-kiln", "2026-12-15T10:00:00Z", "0.2.0-dev.33.6", "0.2.0-dev.33.6", "client", &cli_sha));

    // Same-day Kiln build does NOT let corrupt built-in record yield to pack.
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261215.87bd73b");
    let r_same = build(&f.input());
    assert!(r_same.findings.iter().any(|x| x.id == "unknown-build"));
    assert_eq!(report_json_doc(&r_same)["build"]["installed"]["source"], "none");

    // Earlier-day Kiln build lets BOTH client and server select the multi-side pack cleanly.
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let r_cli = build(&f.input());
    assert!(r_cli.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r_cli.findings);
    assert_eq!(report_json_doc(&r_cli)["build"]["installed"]["side"], "client");
    assert_eq!(report_json_doc(&r_cli)["build"]["installed"]["packId"], multi_id);

    let mut srv_input = f.input();
    let mut srv_inst = f.install(Platform::Windows);
    srv_inst.kind = GameKind::Server;
    srv_inst.exe = "enshrouded_server.exe".into();
    srv_inst.app_id = crate::SERVER_APP_ID;
    srv_input.install = Some(srv_inst);
    let r_srv = build(&srv_input);
    assert!(r_srv.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r_srv.findings);
    assert_eq!(report_json_doc(&r_srv)["build"]["installed"]["side"], "server");
    assert_eq!(report_json_doc(&r_srv)["build"]["installed"]["packId"], multi_id);

    // Tamper ONLY the server build record inside the multi-side pack: client stays valid, server rejects.
    std::fs::write(pack_dir.join(format!("sigdb/builds/server/{srv_sha}.json")), b"tampered").unwrap();
    let r_cli2 = build(&f.input());
    assert!(r_cli2.findings.iter().all(|x| x.id != "unknown-build"));
    assert_eq!(report_json_doc(&r_cli2)["build"]["installed"]["packId"], multi_id);
    let r_srv2 = build(&srv_input);
    assert!(r_srv2.findings.iter().any(|x| x.id == "unknown-build"));
    assert_eq!(report_json_doc(&r_srv2)["build"]["installed"]["source"], "none");
}

#[test]
fn build_pack_static_vs_runtime_rejection_and_log_evidence() {
    let f = Fx::healthy("bp-static-vs-runtime");
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
    f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));

    let pack_id = "0.2.0-dev.33.5_27410447_20261215T010000Z";
    let created = "2026-12-15T01:00:00Z";
    write_installed_pack(&f, pack_id, &PackSpec::valid(pack_id, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));

    // Case A: Static valid pack on disk, while boot.json (same exe & side) recorded runtime overlay rejection.
    let skip_why = "its definitions overlay does not load: pattern GG is not a byte pattern";
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 412, "written": "2026-12-15T02:00:00Z", "side": "client",
        "exe": { "name": "enshrouded.exe", "sha256": sha, "verified": false },
        "policy": "verified-only", "hooks": false,
        "safeIdle": format!("build {sha} is not verified (no build record) and policy is verified-only"),
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": [],
        "buildPack": {
            "id": null, "created": null,
            "reason": "no installed build pack is for this game build and this Kiln",
            "skipped": [{ "id": pack_id, "reason": skip_why }]
        }
    })).unwrap());
    let r_a = build(&f.input());
    assert!(r_a.findings.iter().all(|x| x.id != "unknown-build"), "{:?}", r_a.findings);
    let doc_a = report_json_doc(&r_a);
    assert_eq!(doc_a["build"]["installed"]["packId"], pack_id);
    assert_eq!(doc_a["build"]["installed"]["verified"], true);
    assert_eq!(doc_a["build"]["lastStart"]["from"], "boot.json");
    assert_eq!(doc_a["build"]["lastStart"]["verified"], false);
    assert_eq!(doc_a["build"]["lastStart"]["matchesInstalled"], false);
    assert_eq!(doc_a["build"]["lastStart"]["packSkipped"][0]["id"], pack_id);
    assert_eq!(doc_a["build"]["lastStart"]["packSkipped"][0]["reason"], skip_why);
    assert!(r_a.summary.contains("Build diff:") && r_a.summary.contains("skipped build pack") && r_a.summary.contains("pattern GG"), "{}", r_a.summary);

    // Case B: No boot.json; kiln.log recorded runtime skip + warn_unverified_build (and failed sigdb before `build <sha>:`).
    f.rm("kiln/state/boot.json");
    f.w("kiln/logs/kiln.log", format!(
        "[I 02:00:00.000] [kiln] Kiln 0.2.0-dev.33.5+20261214.87bd73b starting (pid 500)\r\n\
         [I 02:00:00.010] [kiln] side: client\r\n\
         [I 02:00:00.020] [kiln] build pack: none (no installed build pack is for this game build and this Kiln)\r\n\
         [I 02:00:00.021] [kiln] build pack {pack_id} is not used: {skip_why}\r\n\
         [W 02:00:00.030] [kiln] This game version is not verified by Kiln yet (build {sha}). Saves may not be safe and things may not work right. Continuing with mods.\r\n\
         [W 02:00:00.040] [kiln] safe idle: no symbol definitions (client.json)\r\n"
    ));
    let r_b = build(&f.input());
    let doc_b = report_json_doc(&r_b);
    assert_eq!(doc_b["build"]["lastStart"]["from"], "kiln.log");
    assert_eq!(doc_b["build"]["lastStart"]["exeSha256"], sha);
    assert_eq!(doc_b["build"]["lastStart"]["verified"], false);
    assert_eq!(doc_b["build"]["lastStart"]["packSkipped"][0]["id"], pack_id);
    assert_eq!(doc_b["build"]["lastStart"]["matchesInstalled"], false);
    assert!(r_b.summary.contains("kiln.log pack: none") && r_b.summary.contains(&format!("pack skip {pack_id}: {skip_why}")), "{}", r_b.summary);
    assert!(r_b.summary.contains("Build diff:") && r_b.summary.contains("pattern GG"), "{}", r_b.summary);

    // Case C: kiln.log crashed after logging only `side: client` (before build-pack/build verification) -> no fabricated lastStart.
    f.w("kiln/logs/kiln.log", "[I 03:00:00.000] [kiln] Kiln 0.2.0-dev.33.5 starting (pid 600)\r\n[I 03:00:00.010] [kiln] side: client\r\n");
    let r_c = build(&f.input());
    assert!(report_json_doc(&r_c)["build"].get("lastStart").is_none(), "{}", report_json_doc(&r_c));
    assert!(!r_c.summary.contains("Build diff:"), "{}", r_c.summary);

    // Case D: Same pack id replaced in-place with newer `created` timestamp -> detected as Build diff.
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 600, "written": "2026-12-15T02:00:00Z", "side": "client",
        "exe": { "name": "enshrouded.exe", "sha256": sha, "verified": true },
        "policy": "ask", "hooks": true, "safeIdle": null,
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": [],
        "buildPack": { "id": pack_id, "created": "2026-12-15T00:30:00Z", "reason": "older copy of same pack id", "skipped": [] }
    })).unwrap());
    let r_d = build(&f.input());
    let doc_d = report_json_doc(&r_d);
    assert_eq!(doc_d["build"]["lastStart"]["matchesInstalled"], false);
    assert!(r_d.summary.contains("Build diff:") && r_d.summary.contains("2026-12-15T00:30:00Z") && r_d.summary.contains(created), "{}", r_d.summary);

    // Case E: Same-pid boot.json without buildPack field merges kiln.log's active pack evidence.
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 700, "written": "2026-12-15T04:00:00Z", "side": "client",
        "exe": { "name": "enshrouded.exe", "sha256": sha, "verified": true },
        "policy": "ask", "hooks": true, "safeIdle": null,
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": []
    })).unwrap());
    f.w("kiln/logs/kiln.log", format!(
        "[I 04:00:00.000] [kiln] Kiln 0.2.0-dev.33.5+20261214.87bd73b starting (pid 700)\r\n\
         [I 04:00:00.020] [kiln] build pack: this Kiln has no record of this game build; build pack {pack_id} ({created}) has one\r\n\
         [I 04:00:00.040] [kiln] build {sha}: verified [client]\r\n"
    ));
    let r_e = build(&f.input());
    let doc_e = report_json_doc(&r_e);
    assert_eq!(doc_e["build"]["lastStart"]["packId"], pack_id);
    assert_eq!(doc_e["build"]["lastStart"]["source"], "pack");
    assert_eq!(doc_e["build"]["lastStart"]["matchesInstalled"], true);
}

#[test]
fn build_pack_corrupt_boot_no_panic_redaction_and_bounds() {
    let f = Fx::healthy("bp-corrupt-boot-bounds");
    set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
    let huge_reason = format!("bad\n== Findings ==\nC:\\Users\\frostling\\secret token=supersecret {}", "x".repeat(90_000));
    f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
        "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 412, "written": "2026-12-15T02:00:00Z", "side": "client",
        "exe": { "name": "enshrouded.exe", "sha256": "ééééé/home/frostling/secret", "verified": false },
        "policy": "ask", "hooks": false, "safeIdle": null,
        "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
        "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": [],
        "buildPack": {
            "id": null, "created": null, "reason": huge_reason,
            "skipped": [{ "id": "p-frostling", "reason": "token=mysecret /var/home/frostling/file" }]
        }
    })).unwrap());
    let r = build(&f.input());
    let raw_json = file(&r, "report.json").expect("report.json");
    assert!(raw_json.len() <= REPORT_JSON_MAX, "report.json exceeded limit: {}", raw_json.len());
    assert!(!raw_json.contains("frostling") && !raw_json.contains("supersecret") && !raw_json.contains("mysecret"), "{raw_json}");
    assert!(!r.summary.contains("frostling") && !r.summary.contains("supersecret") && !r.summary.contains("mysecret"), "{}", r.summary);
    assert_eq!(r.summary.lines().filter(|l| *l == "== Findings ==").count(), 1, "newline in boot.json must not inject headings");
    let doc = report_json_doc(&r);
    assert!(doc["build"]["lastStart"].get("exeSha256").is_none(), "non-hex exe.sha256 must be ignored: {doc}");
    assert!(!r.summary.contains("ééééé"), "corrupt exe.sha256 must not be printed into summary.txt:\n{}", r.summary);
}

#[cfg(unix)]
#[test]
fn build_pack_unix_symlinks_never_followed() {
    use std::os::unix::fs::symlink;

    // 1. Symlinked kiln/packs root is never followed.
    {
        let f = Fx::healthy("bp-unix-sym-root");
        set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
        let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
        f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));
        let outside_game = Fx::healthy("bp-unix-sym-root-src");
        let pid = "0.2.0-dev.33.5_sym_20261215T010000Z";
        write_installed_pack(&outside_game, pid, &PackSpec::valid(pid, "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        symlink(outside_game.game.join("kiln/packs"), f.game.join("kiln/packs")).unwrap();
        let r = build(&f.input());
        assert!(r.findings.iter().any(|x| x.id == "unknown-build"));
        assert_eq!(report_json_doc(&r)["build"]["installed"]["source"], "none");
    }

    // 2. Symlinked newer pack folder is skipped and falls back to older real pack folder; symlinked files inside pack are rejected.
    {
        let f = Fx::healthy("bp-unix-sym-entry");
        set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
        let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
        f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));
        let real_id = "pack-real-older";
        write_installed_pack(&f, real_id, &PackSpec::valid(real_id, "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        let ext = Fx::healthy("bp-unix-sym-entry-ext");
        let sym_id = "pack-sym-newer";
        let ext_dir = write_installed_pack(&ext, sym_id, &PackSpec::valid(sym_id, "2026-12-15T05:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        symlink(&ext_dir, f.game.join("kiln/packs").join(sym_id)).unwrap();
        let r = build(&f.input());
        assert!(r.findings.iter().all(|x| x.id != "unknown-build"));
        assert_eq!(report_json_doc(&r)["build"]["installed"]["packId"], real_id);

        // Replace real pack's installed.json with a symlink -> rejected.
        let inst = f.game.join("kiln/packs").join(real_id).join("installed.json");
        let outside_inst = f.root.join("outside-installed.json");
        std::fs::copy(&inst, &outside_inst).unwrap();
        std::fs::remove_file(&inst).unwrap();
        symlink(&outside_inst, &inst).unwrap();
        let r2 = build(&f.input());
        assert!(r2.findings.iter().any(|x| x.id == "unknown-build"));
        assert_eq!(report_json_doc(&r2)["build"]["installed"]["source"], "none");
    }

    // 3. Symlinked built-in record (pointing to outside verified JSON) does NOT block a valid later-day installed pack.
    {
        let f = Fx::healthy("bp-unix-sym-own-with-pack");
        set_receipt_version(&f, "client", "0.2.0-dev.33.5+20261214.87bd73b");
        let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
        let rec_file = f.game.join(format!("kiln/sigdb/builds/client/{sha}.json"));
        let outside = f.root.join("outside-verified-own.json");
        std::fs::write(&outside, serde_json::json!({ "sha256": sha, "side": "client", "verified": true }).to_string()).unwrap();
        std::fs::remove_file(&rec_file).unwrap();
        symlink(&outside, &rec_file).unwrap();

        let pid = "0.2.0-dev.33.5_after_sym_20261215T010000Z";
        write_installed_pack(&f, pid, &PackSpec::valid(pid, "2026-12-15T01:00:00Z", "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha));
        let r = build(&f.input());
        assert!(r.findings.iter().all(|x| x.id != "unknown-build"), "valid later-day pack must not be blocked by symlinked own record: {:?}", r.findings);
        assert_eq!(report_json_doc(&r)["build"]["installed"]["source"], "pack");
        assert_eq!(report_json_doc(&r)["build"]["installed"]["packId"], pid);
    }
}

#[test]
fn build_pack_doctor_healthy_builtin_and_shroudforge_landing_agree() {
    // 1. Healthy built-in install: Doctor + report both clean and agree.
    {
        let f = Fx::healthy("bp-doctor-healthy-builtin");
        let dirs = DataDirs::at(f.root.join("data"));
        let inst = f.install(Platform::Windows);
        let scan = crate::doctor::scan(&crate::doctor::ScanInput {
            dirs: &dirs, install: &inst, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
        });
        assert!(scan.findings.is_empty(), "{:?}", scan.findings);
        let mut input = f.input();
        input.install = Some(inst);
        input.findings.extend(crate::doctor::report_game_data(&scan));
        input.findings.extend(crate::doctor::report_finding(&scan));
        let r = build(&input);
        assert_eq!(ids(&r), Vec::<&str>::new(), "{}", r.summary);
        let doc = report_json_doc(&r);
        assert_eq!(doc["build"]["installed"]["source"], "built-in");
        assert_eq!(doc["build"]["installed"]["verified"], true);
        assert_eq!(doc["build"]["lastStart"]["matchesInstalled"], true);
    }

    // 2. Accepted + landed build pack WITH ShroudForge installed (lands into both kiln/sigdb/engine and SF profiles)
    //    plus stale unverified boot.json -> Doctor stays clean, report verifies via pack and highlights Build diff.
    {
        let f = Fx::healthy("bp-doctor-sf-landed");
        let kiln_ver = "0.2.0-dev.33.5+20261214.87bd73b";
        set_receipt_version(&f, "client", kiln_ver);
        let (sha, _) = crate::hash::sha256_file(&f.game.join("enshrouded.exe")).unwrap();
        f.rm(&format!("kiln/sigdb/builds/client/{sha}.json"));
        std::fs::create_dir_all(f.game.join("kiln/plugins/shroudforge/profiles/enshrouded/client")).unwrap();

        let pack_id = "0.2.0-dev.33.5_27410447_20261215T010000Z";
        let created = "2026-12-15T01:00:00Z";
        let mut spec = PackSpec::valid(pack_id, created, "0.2.0-dev.33.5", "0.2.0-dev.33.5", "client", &sha);
        spec.engine_profile = Some((
            "27410447",
            serde_json::json!({
                "schemaVersion": 2, "id": "client-27410447", "target": "enshrouded.exe",
                "image": { "sha256": sha, "timestamp": 1765760000u64, "size": 60000000u64 },
                "provenance": { "status": "read-validated" }
            }),
        ));
        write_installed_pack(&f, pack_id, &spec);
        let landed_lines = crate::buildpacks::land(&f.game, "client", &sha, kiln_ver);
        assert_eq!(landed_lines.iter().filter(|l| l.contains("landed")).count(), 2, "{landed_lines:?}");
        assert!(f.game.join("kiln/sigdb/engine/client/27410447.json").is_file());
        assert!(f.game.join("kiln/plugins/shroudforge/profiles/enshrouded/client/27410447.json").is_file());

        // Stale unverified boot.json from before the pack was installed.
        f.w("kiln/state/boot.json", serde_json::to_vec(&serde_json::json!({
            "format": 1, "kiln": "0.2.0-dev.33.5", "pid": 412, "written": "2026-12-14T23:00:00Z", "side": "client",
            "exe": { "name": "enshrouded.exe", "sha256": sha, "verified": false },
            "policy": "ask", "hooks": true, "safeIdle": null,
            "profile": { "mode": "active", "id": "my-mods", "generation": 3 },
            "paths": { "game": r"Z:\var\home\frostling\Enshrouded" }, "chain": [], "plugins": [], "errors": [],
            "buildPack": { "id": null, "created": null, "reason": "no build packs are installed", "skipped": [] }
        })).unwrap());

        let dirs = DataDirs::at(f.root.join("data"));
        let mut inst = f.install(Platform::Windows);
        inst.build_id = Some("27410447".into());
        let scan = crate::doctor::scan(&crate::doctor::ScanInput {
            dirs: &dirs, install: &inst, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
        });
        assert!(scan.findings.is_empty(), "{:?}", scan.findings);
        let mut input = f.input();
        input.install = Some(inst);
        input.findings.extend(crate::doctor::report_game_data(&scan));
        input.findings.extend(crate::doctor::report_finding(&scan));
        let r = build(&input);
        assert_eq!(ids(&r), Vec::<&str>::new(), "{}", r.summary);
        assert!(r.summary.contains("Build diff:"), "{}", r.summary);
        let doc = report_json_doc(&r);
        assert_eq!(doc["build"]["installed"]["source"], "pack");
        assert_eq!(doc["build"]["installed"]["packId"], pack_id);
        assert_eq!(doc["build"]["installed"]["verified"], true);
        assert_eq!(doc["build"]["lastStart"]["matchesInstalled"], false);
    }
}

#[test]
fn ual_startup_failed_report_finding_is_conditional_and_clean_on_healthy_runs() {
    let ual = crate::pe::build_test_dll(&["XInputGetState", "IsUltimateASILoader"], b"");
    let non_ual = crate::pe::build_test_dll(&["XInputGetState"], b"plain xinput");

    // 1. Positive KR-CDJJ pre-device startup failure with PE-identified UAL: emits ual-startup-failed warning.
    {
        let f = Fx::healthy("ual-report-positive");
        f.w("xinput9_1_0.dll", &ual);
        f.w("plugins/MoveFullChests.asi", b"MZ");
        f.w(
            "kiln/state/boot.json",
            br#"{"format":1,"kiln":"0.2.0-dev.33.6","pid":412,"written":"2026-12-15T12:00:00Z","side":"client","exe":{"name":"enshrouded.exe","verified":true},"policy":"verified-only","hooks":true,"safeIdle":null,"profile":{"mode":"active","id":"my-mods","generation":3},"paths":{"game":"Z:\\var\\home\\frostling\\Enshrouded"},"chain":[{"path":"..\\xinput9_1_0.dll","source":"chain","status":"loaded"}],"plugins":[],"errors":[]}"#,
        );
        f.w(
            "kiln/state/progress.json",
            br#"{"format":1,"pid":412,"started":"2026-12-15T12:00:00Z","side":"client","kiln":"0.2.0-dev.33.6","state":"loading","stage":"game"}"#,
        );
        f.w("kiln/state/overlay-start.guard", b"5 1 2 0 0 0 0.2.0-dev.33.6 hash123\n");
        f.w(
            "kiln/logs/kiln.log",
            "[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.6 starting (pid 412)\r\n\
             [I 12:00:00.050] [kiln] side: client\r\n\
             [I 12:00:00.100] [kiln] boot complete; handing control to the game\r\n\
             [I 12:00:01.000] [service:kiln-ui.dll] ui: game Vulkan instance 000000000A001000 (api 1.3)\r\n",
        );
        let r = build(&f.input());
        let n = finding(&r, "ual-startup-failed");
        assert_eq!(n.level, Level::Warning);
        assert!(n.text.contains("xinput9_1_0.dll"), "{}", n.text);
        assert!(n.text.contains("Ultimate ASI Loader"), "{}", n.text);
        assert!(n.text.contains("MoveFullChests.asi"), "{}", n.text);
        assert!(n.text.contains(".asi"), "{}", n.text);
        assert!(n.text.contains("after Vulkan instance creation"), "{}", n.text);
        assert!(r.summary.contains("[warning]") && r.summary.contains("Ultimate ASI Loader"), "{}", r.summary);
        assert!(r.summary.contains("Overlay guard: trying, stage instance seen"), "{}", r.summary);
    }

    // 2. Negative: healthy UAL install (reached device + menu) -> no ual-startup-failed finding.
    {
        let f = Fx::healthy("ual-report-healthy");
        f.w("xinput9_1_0.dll", &ual);
        f.w("plugins/MoveFullChests.asi", b"MZ");
        f.w(
            "kiln/state/progress.json",
            br#"{"format":1,"pid":412,"started":"2026-12-15T12:00:00Z","side":"client","kiln":"0.2.0-dev.22","state":"ready","stage":"menu"}"#,
        );
        f.w("kiln/state/overlay-start.guard", b"5 0 7 0 0 0 0.2.0-dev.22 hash123\n");
        f.w(
            "kiln/logs/kiln.log",
            "[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\r\n\
             [I 12:00:00.100] [kiln] boot complete; handing control to the game\r\n\
             [I 12:00:01.000] [service:kiln-ui.dll] ui: game Vulkan instance 000000000A001000 (api 1.3)\r\n\
             [I 12:00:01.100] [service:kiln-ui.dll] ui: game Vulkan device 000000000A0EDCB0 (3 queue families requested, functions ok; 1 live)\r\n",
        );
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "ual-startup-failed"), "{:?}", r.findings);
    }

    // 3. Negative: filename-only xinput9_1_0.dll (not PE-classified as UAL) -> no ual-startup-failed finding.
    {
        let f = Fx::healthy("ual-report-non-ual");
        f.w("xinput9_1_0.dll", &non_ual);
        f.w(
            "kiln/state/progress.json",
            br#"{"format":1,"pid":412,"started":"2026-12-15T12:00:00Z","side":"client","kiln":"0.2.0-dev.22","state":"loading","stage":"game"}"#,
        );
        f.w("kiln/state/overlay-start.guard", b"5 1 2 0 0 0 0.2.0-dev.22 hash123\n");
        f.w(
            "kiln/logs/kiln.log",
            "[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.22 starting (pid 412)\r\n\
             [I 12:00:00.100] [kiln] boot complete; handing control to the game\r\n\
             [I 12:00:01.000] [service:kiln-ui.dll] ui: game Vulkan instance 000000000A001000 (api 1.3)\r\n",
        );
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "ual-startup-failed"), "{:?}", r.findings);
    }

    // 4. Negative: KR-95K6 later Vulkan device loss ~13 min into a hosted session -> NEVER gets early-start UAL advice.
    {
        let f = Fx::healthy("ual-report-kr-95k6");
        f.w("xinput9_1_0.dll", &ual);
        f.w("plugins/MoveFullChests.asi", b"MZ");
        f.w(
            "kiln/state/boot.json",
            br#"{"format":1,"kiln":"0.2.0-dev.33.6","pid":412,"written":"2026-12-15T12:27:00Z","side":"client","exe":{"name":"enshrouded.exe","verified":true},"policy":"verified-only","hooks":true,"safeIdle":null,"profile":{"mode":"active","id":"my-mods","generation":3},"paths":{"game":"Z:\\var\\home\\frostling\\Enshrouded"},"chain":[{"path":"..\\xinput9_1_0.dll","source":"chain","status":"loaded"}],"plugins":[],"errors":[]}"#,
        );
        f.w(
            "kiln/state/progress.json",
            br#"{"format":1,"pid":412,"started":"2026-12-15T12:27:00Z","side":"client","kiln":"0.2.0-dev.33.6","state":"ready","worldMs":18500}"#,
        );
        f.w("kiln/state/overlay-start.guard", b"5 0 7 0 0 0 0.2.0-dev.33.6 hash123\n");
        f.w(
            "kiln/logs/kiln.log",
            "[I 12:27:00.000] [kiln] Kiln 0.2.0-dev.33.6 starting (pid 412)\r\n\
             [I 12:27:00.100] [kiln] boot complete; handing control to the game\r\n\
             [I 12:27:01.000] [service:kiln-ui.dll] ui: game Vulkan instance 000000000A001000 (api 1.3)\r\n\
             [I 12:27:01.100] [service:kiln-ui.dll] ui: game Vulkan device 000000000A0EDCB0 (3 queue families requested, functions ok; 1 live)\r\n\
             [I 12:27:02.000] [service:kiln-ui.dll] ui: swapchain 2560x1440 format 44 colour space 0, 3+ images, window 0000000000020282\r\n\
             [I 12:27:04.000] [service:kiln-ui.dll] ui: main menu drew: told the start's progress (rc 0)\r\n\
             [I 12:27:18.500] [kiln] tick: server world 0x12340000 started (session 1, thread 400)\r\n",
        );
        f.w(
            "enshrouded.log",
            "[I 12:40:00,000] [graphics] vkWaitForFences timed out after 10 s\r\n[E 12:40:00,100] [graphics] Vulkan device lost (VK_ERROR_DEVICE_LOST)\r\n",
        );
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "ual-startup-failed"), "{:?}", r.findings);
        assert!(r.summary.contains("Overlay guard: complete, stage first frame presented"), "{}", r.summary);
    }
}

#[test]
fn loaded_proxy_incomplete_boot_distinguishes_proxy_ran_old_logs_and_later_failures() {
    let sf_dll = crate::pe::build_test_dll(&["ShroudforgeSetDinput8Provider"], b"");
    let eml_dll = crate::pe::build_test_dll(&[], b"eml_log_file_path");
    let set_dll = crate::pe::build_test_dll(&[], b"shrouded_engine_tweaks");
    let unknown_dll = crate::pe::build_test_dll(&["GetFileVersionInfoW"], b"unrelated dll");

    let proxy_line = |pid: u32, t: i64| {
        let (y, mo, d, h, mi, s) = crate::util::utc_secs(t);
        format!("Kiln proxy 0.2.0-dev.33.5 (dinput8.dll, pid {pid}) {y:04}-{mo:02}-{d:02} {h:02}:{mi:02}:{s:02}\r\n")
    };
    let at = |secs: i64| SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(secs as u64);
    let now = crate::util::unix(SystemTime::now());

    // 1. Launcher start + current proxy.log ("entry gate installed") + older kiln.log/boot.json + confirmed loaders:
    //    emits proxy-boot-incomplete (NOT not-loaded), no antivirus/missing-proxy blame, lists confirmed loaders without causation.
    {
        let f = Fx::healthy("proxy-incomplete-launch");
        f.w("winmm.dll", &sf_dll);
        f.w("dbghelp.dll", &eml_dll);
        f.w("powrprof.dll", &set_dll);
        f.w("version.dll", &unknown_dll);
        set_mtime(&f.game.join("kiln/state/boot.json"), at(now - 7200));
        set_mtime(&f.game.join("kiln/logs/kiln.log"), at(now - 7200));
        f.w("kiln/logs/proxy.log", format!("{}entry gate installed\r\n", proxy_line(9120, now - 5)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 4));
        let dirs = DataDirs::at(f.root.join("data"));
        std::fs::create_dir_all(dirs.installs()).unwrap();
        std::fs::write(
            dirs.installs().join("c7a3e1f0-2b4d-4e6f-8a9b-0c1d2e3f4a5b.launch.json"),
            format!(r#"{{"fingerprint":"kms1:x","mode":"profile","launched":"{}"}}"#, crate::util::rfc3339(now - 6)),
        ).unwrap();
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "not-loaded"), "{:?}", r.findings);
        let n = finding(&r, "proxy-boot-incomplete");
        assert_eq!(n.level, Level::Problem);
        assert!(n.text.contains("entry gate installed"), "{}", n.text);
        assert!(n.text.contains("winmm.dll (ShroudForge)"), "{}", n.text);
        assert!(n.text.contains("dbghelp.dll (EML"), "{}", n.text);
        assert!(n.text.contains("powrprof.dll (Shrouded Engine Tweaks)"), "{}", n.text);
        assert!(!n.text.contains("version.dll"), "unconfirmed DLL must not be listed as confirmed loader: {}", n.text);
        assert!(n.text.contains("presence alone does not identify"), "{}", n.text);
        assert!(n.text.contains("kiln.log is older") && n.text.contains("boot.json is older"), "{}", n.text);
        assert!(n.text.contains("shroudforge/logs/shroudforge-client.log") && n.text.contains("Kiln Doctor"), "{}", n.text);
        assert!(!n.text.to_ascii_lowercase().contains("antivirus"), "{}", n.text);
        assert!(r.summary.contains("proxy.log:     Kiln proxy 0.2.0-dev.33.5 (pid 9120"), "{}", r.summary);
    }

    // 2. Direct Steam start (no last_launch) with fresh proxy.log ("entry gate installed") and no matching kiln.log/boot.json:
    //    emits proxy-boot-incomplete, updates boot.json none wording when boot.json is missing.
    {
        let f = Fx::healthy("proxy-incomplete-direct-steam");
        f.rm("kiln/state/boot.json");
        f.rm("kiln/logs/kiln.log");
        f.w("winmm.dll", &sf_dll);
        f.w("kiln/logs/proxy.log", format!("{}entry gate installed\r\n", proxy_line(9200, now - 10)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 9));
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "not-loaded"), "{:?}", r.findings);
        let n = finding(&r, "proxy-boot-incomplete");
        assert_eq!(n.level, Level::Problem);
        assert!(n.text.contains("entry gate installed") && n.text.contains("winmm.dll (ShroudForge)"), "{}", n.text);
        assert!(r.summary.contains("Kiln's proxy ran in proxy.log, but Kiln's core did not write boot.json"), "{}", r.summary);
        assert!(r.short.contains("proxy ran (pid 9200, entry gate installed); no boot.json"), "{}", r.short);
    }

    // 3. Later failure after Kiln's core started (matching proxy.log + matching kiln.log pid 9300, no boot.json):
    //    distinguished from pre-core proxy stop and never blames missing proxy/antivirus.
    {
        let f = Fx::healthy("proxy-later-core-failure");
        f.rm("kiln/state/boot.json");
        f.w("kiln/logs/proxy.log", format!("{}entry gate installed\r\nchain: 0 chained DLL(s) handled\r\n", proxy_line(9300, now - 10)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 9));
        f.w("kiln/logs/kiln.log", "[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.5 starting (pid 9300)\r\n[E 12:00:01.000] [kiln] fatal init error\r\n");
        set_mtime(&f.game.join("kiln/logs/kiln.log"), at(now - 8));
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "not-loaded"), "{:?}", r.findings);
        let n = finding(&r, "proxy-boot-incomplete");
        assert!(n.text.contains("started Kiln's core") && n.text.contains("kiln.log"), "{}", n.text);
        assert!(!n.text.to_ascii_lowercase().contains("antivirus"), "{}", n.text);
    }

    // 4. Healthy control: matching proxy.log + matching boot.json + matching kiln.log beside standalone ShroudForge winmm.dll.
    {
        let f = Fx::healthy("proxy-healthy-control");
        f.w("winmm.dll", &sf_dll);
        f.w("kiln/logs/proxy.log", format!("{}entry gate installed\r\nchain: 0 chained DLL(s) handled\r\n", proxy_line(412, now - 20)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 19));
        set_mtime(&f.game.join("kiln/state/boot.json"), at(now - 18));
        set_mtime(&f.game.join("kiln/logs/kiln.log"), at(now - 18));
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| matches!(x.id.as_str(), "proxy-boot-incomplete" | "proxy-starting" | "not-loaded")), "{:?}", r.findings);
    }

    // 5. Stale proxy.log control: old proxy.log (1h ago) before a newer launcher launch that wrote nothing -> still not-loaded!
    {
        let f = Fx::healthy("proxy-stale-before-launch");
        f.w("kiln/logs/proxy.log", format!("{}entry gate installed\r\n", proxy_line(5000, now - 3600)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 3599));
        set_mtime(&f.game.join("kiln/state/boot.json"), at(now - 3600));
        let dirs = DataDirs::at(f.root.join("data"));
        std::fs::create_dir_all(dirs.installs()).unwrap();
        std::fs::write(
            dirs.installs().join("c7a3e1f0-2b4d-4e6f-8a9b-0c1d2e3f4a5b.launch.json"),
            format!(r#"{{"fingerprint":"kms1:x","mode":"profile","launched":"{}"}}"#, crate::util::rfc3339(now - 5)),
        ).unwrap();
        let r = build(&f.input());
        assert!(r.findings.iter().any(|x| x.id == "not-loaded"), "{:?}", r.findings);
        assert!(!r.findings.iter().any(|x| x.id == "proxy-boot-incomplete"), "{:?}", r.findings);
    }

    // 6. Stale proxy.log control without launcher launch: old proxy.log (1h ago) + fresh enshrouded.log now -> no proxy-boot-incomplete.
    {
        let f = Fx::healthy("proxy-stale-before-game-log");
        f.rm("kiln/state/boot.json");
        f.rm("kiln/logs/kiln.log");
        f.w("kiln/logs/proxy.log", format!("{}entry gate installed\r\n", proxy_line(5001, now - 3600)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 3599));
        f.w("enshrouded.log", "[I 00:00:01,000] fresh run without proxy\n");
        set_mtime(&f.game.join("enshrouded.log"), at(now));
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "proxy-boot-incomplete"), "{:?}", r.findings);
    }

    // 7. Play-once vanilla proxy.log after a launcher launch: clean (no proxy-boot-incomplete or not-loaded).
    {
        let f = Fx::healthy("proxy-play-once-vanilla");
        f.rm("kiln/state/boot.json");
        f.w("kiln/logs/proxy.log", format!("{}play-once vanilla: no chained DLL, no Kiln for this start\r\n", proxy_line(5002, now - 5)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 4));
        let dirs = DataDirs::at(f.root.join("data"));
        std::fs::create_dir_all(dirs.installs()).unwrap();
        std::fs::write(
            dirs.installs().join("c7a3e1f0-2b4d-4e6f-8a9b-0c1d2e3f4a5b.launch.json"),
            format!(r#"{{"fingerprint":"kms1:x","mode":"profile","launched":"{}"}}"#, crate::util::rfc3339(now - 6)),
        ).unwrap();
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| matches!(x.id.as_str(), "proxy-boot-incomplete" | "not-loaded")), "{:?}", r.findings);
    }
}

#[test]
fn shroudforge_client_log_collects_bounded_redacted_startup_evidence_with_privacy_and_consent() {
    let f = Fx::healthy("sf-client-log-main");
    // Seed a player name in kiln.log so the report's player dictionary catches it in shroudforge-client.log too.
    f.w(
        "kiln/logs/kiln.log",
        "[I 11:00:00.000] [kiln] Kiln 0.2.0-dev.33.5 starting (pid 412)\r\n\
         [I 11:00:01.000] [service:kiln-players.dll] players: joined slot 1 entity 7 'BobFriend' (steam 76561198012345678)\r\n\
         [I 11:00:02.000] [kiln] boot complete; handing control to the game\r\n",
    );
    // Out-of-root modloader-config.json pointing paths.logs elsewhere MUST be ignored.
    let external = f.root.join("outside-sf-logs");
    std::fs::create_dir_all(&external).unwrap();
    std::fs::write(external.join("shroudforge-client.log"), "[INFO] ShroudForge OUT_OF_ROOT_SENTINEL startup\n").unwrap();
    f.w(
        "shroudforge/config/modloader-config.json",
        serde_json::json!({"paths": {"logs": external.display().to_string()}}).to_string(),
    );

    let huge_line = format!("[INFO] ShroudForge startup {}\n", "x".repeat(1200));
    let log_content = format!(
        "[INFO] ShroudForge bootstrap 1.8.0 starting at /var/home/frostling/Enshrouded for user frostling\r\n\
         [INFO] Asset pregame prepare: backup enshrouded.kfc_resources.bak size mismatch (218697728 vs 217018368)\r\n\
         [WARN] ShroudForge host BobFriend saw contact alice@example.com from 203.0.113.42 steam 76561198012345678\r\n\
         [ERROR] ShroudForge pregame phase failed: restoring stale backup refused\r\n\
         [CHAT] BobFriend: secret party chat message\r\n\
         [ERROR] [CHAT] world chat: error keyword must still drop chat line\r\n\
         [INFO] ShroudForge Authorization: Bearer super_secret_token_999\r\n\
         [ERROR] ShroudForge failed webhook https://discord.com/api/webhooks/123456/secret_hook_val\r\n\
         [INFO] ShroudForge password=hunter2_secret api_key=sk_live_never_emit\r\n\
         -----BEGIN PRIVATE KEY-----\r\n\
         [INFO] frame tick 999999 inventory sync idle\r\n\
         {huge_line}\
         [ERROR] UNTERMINATED_TRAILING_FRAGMENT_NO_NEWLINE"
    );
    f.w("shroudforge/logs/shroudforge-client.log", &log_content);

    // 1. Default build: included as excludable FileGroup::Mods, startup lines kept & redacted, private/chat/out-of-root absent.
    let r = build(&f.input());
    assert_eq!(file_kind(SF_CLIENT_LOG_FILE), (FileGroup::Mods, "shroudforge-log"));
    assert!(excludable(SF_CLIENT_LOG_FILE));
    let sf_entry = file(&r, SF_CLIENT_LOG_FILE).expect("shroudforge-client.log must be in zip");
    assert!(sf_entry.contains("ShroudForge bootstrap 1.8.0 starting"), "{sf_entry}");
    assert!(sf_entry.contains("218697728 vs 217018368"), "{sf_entry}");
    assert!(sf_entry.contains("pregame phase failed"), "{sf_entry}");
    assert!(sf_entry.contains("<home>") && sf_entry.contains("<email>") && sf_entry.contains("<ip>") && sf_entry.contains("<steamid>") && sf_entry.contains("<player>"), "{sf_entry}");
    assert!(r.summary.contains("ShroudForge log: 4 startup lines in game/shroudforge/logs/shroudforge-client.log"), "{}", r.summary);
    assert!(r.summary.contains("pregame phase failed"), "{}", r.summary);

    // Verify zero leaks across EVERY file in the report, summary.txt, and short summary.
    let mut all_text = format!("{}\n{}\n", r.summary, r.short);
    for (_, bytes) in &r.files {
        all_text.push_str(&String::from_utf8_lossy(bytes));
        all_text.push('\n');
    }
    for forbidden in [
        "OUT_OF_ROOT_SENTINEL",
        "secret party chat",
        "must still drop chat",
        "super_secret_token_999",
        "secret_hook_val",
        "hunter2_secret",
        "sk_live_never_emit",
        "BEGIN PRIVATE KEY",
        "inventory sync idle",
        "UNTERMINATED_TRAILING_FRAGMENT",
        "alice@example.com",
        "203.0.113.42",
        "76561198012345678",
        "BobFriend",
        "/var/home/frostling",
    ] {
        assert!(!all_text.contains(forbidden), "leaked forbidden text {forbidden:?}");
    }

    // 2. Consent / exclusion: excluding by exact path or by other-mods removes it from zip AND summary.txt.
    for excl in [SF_CLIENT_LOG_FILE, EXCLUDE_OTHER_MODS] {
        let mut inp = f.input();
        inp.exclude = vec![excl.into()];
        let rx = build(&inp);
        assert!(file(&rx, SF_CLIENT_LOG_FILE).is_none(), "excluded by {excl}");
        assert!(rx.left_out.iter().any(|(n, _)| n == SF_CLIENT_LOG_FILE), "listed in left_out for {excl}");
        assert!(!rx.summary.contains("ShroudForge log:"), "excluded log must not leak into summary.txt for {excl}: {}", rx.summary);
        assert!(!rx.summary.contains("pregame phase failed"), "excluded content must not leak into summary.txt for {excl}");
        let c = contents(&rx);
        let cf = c.files.iter().find(|x| x.path == SF_CLIENT_LOG_FILE).expect("listed in contents");
        assert!(cf.excludable && cf.excluded && cf.group == FileGroup::Mods);
    }

    // 3. Staleness: log older than last start by >120 s is marked in summary.txt.
    let old = SystemTime::now() - std::time::Duration::from_secs(7200);
    set_mtime(&f.game.join("shroudforge/logs/shroudforge-client.log"), old);
    let r_old = build(&f.input());
    assert!(r_old.summary.contains("[older than last start, modified "), "{}", r_old.summary);

    // 4. Bounds: > SF_STARTUP_MAX_LINES keeps newest lines within caps.
    let mut many = String::new();
    for i in 0..(SF_STARTUP_MAX_LINES + 50) {
        many.push_str(&format!("[INFO] ShroudForge startup line {i:04}\n"));
    }
    f.w("shroudforge/logs/shroudforge-client.log", &many);
    let r_many = build(&f.input());
    let capped = file(&r_many, SF_CLIENT_LOG_FILE).expect("capped log");
    assert!(capped.contains(&format!("line {:04}", SF_STARTUP_MAX_LINES + 49)), "newest kept");
    assert!(!capped.contains("line 0000"), "oldest dropped");
    assert!(capped.lines().count() <= SF_STARTUP_MAX_LINES + 1, "note + at most SF_STARTUP_MAX_LINES lines");
    assert!(capped.len() <= SF_STARTUP_MAX_BYTES + 256);

    // 5. Healthy control without shroudforge-client.log: no file, no error, no summary line.
    f.rm("shroudforge/logs/shroudforge-client.log");
    let r_none = build(&f.input());
    assert!(file(&r_none, SF_CLIENT_LOG_FILE).is_none());
    assert!(!r_none.summary.contains("ShroudForge log:"));
    assert!(!r_none.errors.iter().any(|e| e.contains("shroudforge-client.log")), "{:?}", r_none.errors);

    // 6. Dedicated server never collects shroudforge-client.log.
    f.w("shroudforge/logs/shroudforge-client.log", "[INFO] ShroudForge startup server test\n");
    let mut srv_inp = f.input();
    srv_inp.install.as_mut().unwrap().kind = GameKind::Server;
    let r_srv = build(&srv_inp);
    assert!(file(&r_srv, SF_CLIENT_LOG_FILE).is_none());
    assert!(!r_srv.summary.contains("ShroudForge log:"));

    // 7. Unix symlink, hard-link, case-variant, and ambiguous-case protections.
    #[cfg(unix)]
    {
        use std::os::unix::fs::symlink;
        // Case-variant directory/file names (Proton) work when unambiguous.
        let fc = Fx::healthy("sf-client-log-case");
        fc.w("ShroudForge/Logs/ShroudForge-Client.log", "[INFO] ShroudForge startup case variant\n");
        let rc = build(&fc.input());
        assert!(file(&rc, SF_CLIENT_LOG_FILE).is_some_and(|t| t.contains("case variant")));

        // Ambiguous case collision refused cleanly. Only a case-sensitive file system can hold both folders; on one that
        // ignores case (macOS by default) the second write lands in the same folder, so there is nothing ambiguous.
        if !fc.game.join("shroudforge").exists() {
            fc.w("ShroudForge/logs/shroudforge-client.log", "[INFO] ShroudForge startup second dir\n");
            let r_amb = build(&fc.input());
            assert!(file(&r_amb, SF_CLIENT_LOG_FILE).is_none());
            assert!(r_amb.errors.iter().any(|e| e.contains(SF_CLIENT_LOG_FILE) && e.contains("ambiguous")), "{:?}", r_amb.errors);
        }

        // Symlink file refused without leaking target content.
        let fs_file = Fx::healthy("sf-client-log-symfile");
        let secret = fs_file.root.join("secret-target.log");
        std::fs::write(&secret, "[INFO] ShroudForge SYMLINK_FILE_SECRET\n").unwrap();
        std::fs::create_dir_all(fs_file.game.join("shroudforge/logs")).unwrap();
        symlink(&secret, fs_file.game.join("shroudforge/logs/shroudforge-client.log")).unwrap();
        let r_sf = build(&fs_file.input());
        assert!(file(&r_sf, SF_CLIENT_LOG_FILE).is_none());
        assert!(!r_sf.summary.contains("SYMLINK_FILE_SECRET"));
        assert!(r_sf.errors.iter().any(|e| e.contains(SF_CLIENT_LOG_FILE)), "{:?}", r_sf.errors);

        // Symlink logs/ dir refused.
        let fs_dir = Fx::healthy("sf-client-log-symdir");
        let ext_dir = fs_dir.root.join("ext-logs");
        std::fs::create_dir_all(&ext_dir).unwrap();
        std::fs::write(ext_dir.join("shroudforge-client.log"), "[INFO] ShroudForge SYMLINK_DIR_SECRET\n").unwrap();
        std::fs::create_dir_all(fs_dir.game.join("shroudforge")).unwrap();
        symlink(&ext_dir, fs_dir.game.join("shroudforge/logs")).unwrap();
        let r_sd = build(&fs_dir.input());
        assert!(file(&r_sd, SF_CLIENT_LOG_FILE).is_none());
        assert!(!r_sd.summary.contains("SYMLINK_DIR_SECRET"));
        assert!(r_sd.errors.iter().any(|e| e.contains(SF_CLIENT_LOG_FILE)), "{:?}", r_sd.errors);

        // Hard link refused.
        let fh = Fx::healthy("sf-client-log-hardlink");
        let outside = fh.root.join("hardlink-source.log");
        std::fs::write(&outside, "[INFO] ShroudForge HARDLINK_SECRET\n").unwrap();
        std::fs::create_dir_all(fh.game.join("shroudforge/logs")).unwrap();
        std::fs::hard_link(&outside, fh.game.join("shroudforge/logs/shroudforge-client.log")).unwrap();
        let r_hl = build(&fh.input());
        assert!(file(&r_hl, SF_CLIENT_LOG_FILE).is_none());
        assert!(!r_hl.summary.contains("HARDLINK_SECRET"));
        assert!(r_hl.errors.iter().any(|e| e.contains(SF_CLIENT_LOG_FILE) && e.contains("hard link")), "{:?}", r_hl.errors);
    }
}

#[test]
fn review_proxy_later_core_failure_slow_healthy_start_and_truncated_proxy_log() {
    let proxy_line = |pid: u32, t: i64| {
        let (y, mo, d, h, mi, s) = crate::util::utc_secs(t);
        format!("Kiln proxy 0.2.0-dev.33.5 (dinput8.dll, pid {pid}) {y:04}-{mo:02}-{d:02} {h:02}:{mi:02}:{s:02}\r\n")
    };
    let at = |secs: i64| SystemTime::UNIX_EPOCH + std::time::Duration::from_secs(secs as u64);
    let now = crate::util::unix(SystemTime::now());

    // 1. Later core failure >10 s after proxy.log (same PID 9301, no boot.json, no last_launch):
    //    kiln.log belongs to THIS start and must NOT suppress proxy-boot-incomplete.
    {
        let f = Fx::healthy("review-proxy-later-core-25s");
        f.rm("kiln/state/boot.json");
        f.w("kiln/logs/proxy.log", format!("{}entry gate installed\r\n", proxy_line(9301, now - 35)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 34));
        f.w(
            "kiln/logs/kiln.log",
            "[I 12:00:00.000] [kiln] Kiln 0.2.0-dev.33.5 starting (pid 9301)\r\n\
             [E 12:00:25.000] [kiln] startup failed after asset pass\r\n",
        );
        set_mtime(&f.game.join("kiln/logs/kiln.log"), at(now - 10));
        let r = build(&f.input());
        let n = finding(&r, "proxy-boot-incomplete");
        assert_eq!(n.level, Level::Problem);
        assert!(n.text.contains("started Kiln's core") && n.text.contains("kiln.log"), "{}", n.text);
    }

    // 2. Negative control: kiln.log from a DIFFERENT PID written 25 s after proxy.log proves a newer start
    //    superseded the stale proxy.log and must NOT emit proxy-boot-incomplete.
    {
        let f = Fx::healthy("review-proxy-stale-other-kiln-pid");
        f.rm("kiln/state/boot.json");
        f.w("kiln/logs/proxy.log", format!("{}entry gate installed\r\n", proxy_line(9301, now - 35)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 34));
        f.w(
            "kiln/logs/kiln.log",
            "[I 12:00:25.000] [kiln] Kiln 0.2.0-dev.33.5 starting (pid 9999)\r\n",
        );
        set_mtime(&f.game.join("kiln/logs/kiln.log"), at(now - 10));
        let r = build(&f.input());
        assert!(!r.findings.iter().any(|x| x.id == "proxy-boot-incomplete"), "{:?}", r.findings);
    }

    // 3. Healthy slow start (>450 s) where gate_entry appended a post-boot line to proxy.log after boot.json
    //    was written (same PID 412): must stay healthy (no proxy-boot-incomplete).
    {
        let f = Fx::healthy("review-proxy-healthy-slow-postboot");
        f.w(
            "kiln/logs/proxy.log",
            format!(
                "{}entry gate installed\r\nchain: 0 chained DLL(s) handled\r\nentry gate: a DLL loaded during Kiln boot patched the game's entry point; its patch runs now, before the game's own entry\r\n",
                proxy_line(412, now - 520)
            ),
        );
        set_mtime(&f.game.join("kiln/state/boot.json"), at(now - 40));
        set_mtime(&f.game.join("kiln/logs/kiln.log"), at(now - 30));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 10));
        let r = build(&f.input());
        assert!(
            !r.findings.iter().any(|x| matches!(x.id.as_str(), "proxy-boot-incomplete" | "proxy-starting" | "not-loaded")),
            "{:?}",
            r.findings
        );
    }

    // 4. Truncated proxy.log (> SMALL_LOG_MAX) where "entry gate installed" is on line 2 (head only)
    //    and kiln.log exists on disk without a boot header: must keep "entry gate installed" and must NOT
    //    claim "kiln.log is missing".
    {
        let f = Fx::healthy("review-proxy-truncated-and-partial-kiln-log");
        f.rm("kiln/state/boot.json");
        f.w("kiln/logs/kiln.log", "partial older kiln log without starting line\r\n");
        set_mtime(&f.game.join("kiln/logs/kiln.log"), at(now - 3600));
        let mut big_proxy = format!("{}entry gate installed\r\n", proxy_line(9400, now - 10));
        while big_proxy.len() <= SMALL_LOG_MAX as usize + 4096 {
            big_proxy.push_str("chain: chain.ini: note filler line for proxy truncation coverage\r\n");
        }
        f.w("kiln/logs/proxy.log", &big_proxy);
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 9));
        let r = build(&f.input());
        let n = finding(&r, "proxy-boot-incomplete");
        assert!(n.text.contains("entry gate installed"), "{}", n.text);
        assert!(r.summary.contains("entry gate installed"), "{}", r.summary);
        assert!(!n.text.contains("kiln.log is missing"), "existing kiln.log must not be called missing: {}", n.text);
    }

    // 5. Play-once vanilla with no boot.json: summary.txt explains play-once vanilla rather than missing core boot.
    {
        let f = Fx::healthy("review-proxy-vanilla-summary");
        f.rm("kiln/state/boot.json");
        f.w("kiln/logs/proxy.log", format!("{}play-once vanilla: no chained DLL, no Kiln for this start\r\n", proxy_line(9401, now - 5)));
        set_mtime(&f.game.join("kiln/logs/proxy.log"), at(now - 4));
        let r = build(&f.input());
        assert!(r.summary.contains("play-once vanilla"), "{}", r.summary);
        assert!(!r.summary.contains("Kiln's core did not write boot.json"), "{}", r.summary);
    }
}

#[test]
fn review_shroudforge_log_chronological_cap_redaction_cap_and_privacy_filter_precision() {
    // 1. Chronological continuity under SF_STARTUP_MAX_BYTES: a short line OLDER than a dropped longer line
    //    must NOT be spliced ahead of newer lines.
    {
        let f = Fx::healthy("review-sf-log-chrono-cap");
        let mut raw = String::from("[INFO] ShroudForge OLDER_SHORT_BEFORE_CUTOFF\n");
        let filler = "a".repeat(860);
        for i in 0..45 {
            raw.push_str(&format!("[INFO] ShroudForge startup entry {i:03} {filler}\n"));
        }
        f.w("shroudforge/logs/shroudforge-client.log", &raw);
        let r = build(&f.input());
        let entry = file(&r, SF_CLIENT_LOG_FILE).expect("sf log present");
        assert!(entry.contains("entry 044"), "newest line kept");
        assert!(!entry.contains("entry 000"), "older long line dropped by byte cap");
        assert!(
            !entry.contains("OLDER_SHORT_BEFORE_CUTOFF"),
            "older short line before the cutoff must not be cherry-picked out of order"
        );
    }

    // 2. Redaction expansion must stay within SF_STARTUP_MAX_BYTES for the body.
    {
        let f = Fx::healthy("review-sf-log-redact-cap");
        let mut raw = String::new();
        // Repeat a 12-char email that expands? Better: use a 4-char home/user name that expands to <user> (6 chars)
        // plus many 2-char-shorter-than-<player> tokens or short IP 1.2.3.4? Actually IP 1.2.3.4 (7) -> <ip> (4),
        // while short username "ab" -> whole-word only, 4-char username "jane" (4) -> <user> (6) (+50% expansion!).
        let mut line = String::from("[INFO] ShroudForge startup");
        for _ in 0..140 {
            line.push_str(" jane");
        }
        line.push('\n');
        for i in 0..60 {
            raw.push_str(&format!("[INFO] ShroudForge line {i:02} {}", &line[26..]));
        }
        f.w("shroudforge/logs/shroudforge-client.log", &raw);
        let mut inp = f.input();
        inp.redactor = Some(Redactor::new(Some("/home/jane"), Some("jane"), None));
        let r = build(&inp);
        let entry = file(&r, SF_CLIENT_LOG_FILE).expect("sf log present");
        let body = entry.split_once('\n').map(|(_, b)| b).unwrap_or(entry);
        assert!(
            body.len() <= SF_STARTUP_MAX_BYTES,
            "redacted body length {} exceeded SF_STARTUP_MAX_BYTES ({})",
            body.len(),
            SF_STARTUP_MAX_BYTES
        );
    }

    // 3. Privacy filter precision: no false positives on "disk-", "task-", "basic bootstrap",
    //    and drop quoted/spaced secrets, JWTs, sk_live_/sk- tokens, and URL userinfo credentials.
    {
        let f = Fx::healthy("review-sf-log-filter-precision");
        let content = concat!(
            "[INFO] ShroudForge basic bootstrap check passed\r\n",
            "[WARN] ShroudForge disk-check and task-runner verified enshrouded.kfc\r\n",
            "[ERROR] ShroudForge config {\"secret\": \"JSON_SECRET_LEAK\"} failed\r\n",
            "[ERROR] ShroudForge config {\"token\": \"JSON_TOKEN_LEAK\"} failed\r\n",
            "[ERROR] ShroudForge secret = SPACED_SECRET_LEAK failed\r\n",
            "[ERROR] ShroudForge token = SPACED_TOKEN_LEAK failed\r\n",
            "[ERROR] ShroudForge stripe key sk_live_STRIPE_LEAK failed\r\n",
            "[ERROR] ShroudForge openai key sk-proj-OPENAI_LEAK failed\r\n",
            "[ERROR] ShroudForge jwt eyJhbGciOiJIUzI1NiJ9.JWT_PAYLOAD_LEAK.sig failed\r\n",
            "[ERROR] ShroudForge fetch https://myuser:URL_PASS_LEAK@api.example.com/init failed\r\n",
        );
        f.w("shroudforge/logs/shroudforge-client.log", content);
        let r = build(&f.input());
        let entry = file(&r, SF_CLIENT_LOG_FILE).expect("sf log present");
        assert!(entry.contains("basic bootstrap check passed"), "basic startup line must survive: {entry}");
        assert!(entry.contains("disk-check and task-runner"), "disk-/task- words must not hit sk- deny: {entry}");
        for leak in [
            "JSON_SECRET_LEAK",
            "JSON_TOKEN_LEAK",
            "SPACED_SECRET_LEAK",
            "SPACED_TOKEN_LEAK",
            "STRIPE_LEAK",
            "OPENAI_LEAK",
            "JWT_PAYLOAD_LEAK",
            "URL_PASS_LEAK",
        ] {
            assert!(!entry.contains(leak), "privacy filter leaked {leak}: {entry}");
            assert!(!r.summary.contains(leak), "summary leaked {leak}: {}", r.summary);
        }
    }
}

#[test]
fn kr_2sxv_report_unlisted_wording_for_shroudforge_switched_off_hand_eml() {
    let _sf_env = crate::own_loaders::test_shroudforge_env(None);
    // Client: hand-placed EML folders switched off by ShroudForge must direct to MODS > Mods > ShroudForge, not Library/drop-ins.
    let f = Fx::healthy("kr-2sxv-report");
    f.w("kiln/plugins/kiln-shroudforge.dll", b"x");
    f.w("kiln/plugins/shroudforge/shroudforge-runtime.dll", b"x");
    f.w("mods/rusty_core/mod.json", br#"{"id":"rusty_core","name":"Rusty Core","version":"1.0.0"}"#);
    f.w("mods/rusty_core/src/mod.lua", b"return {}");
    f.w("mods/rusty_city/mod.json", br#"{"id":"rusty_city","name":"Rusty City","version":"1.0.0"}"#);
    f.w("mods/rusty_city/src/mod.lua", b"return {}");
    f.profile(
        serde_json::json!(true),
        serde_json::json!({"shroudforge": [{"id": "unifiedemltweaks", "version": "2.1.8", "path": "mods/unifiedemltweaks"}]}),
    );
    let r = build(&f.input());
    let u = finding(&r, "unlisted-mods");
    assert!(u.text.contains("mods/rusty_core") && u.text.contains("mods/rusty_city"), "{}", u.text);
    assert!(u.text.contains("MODS > Mods > ShroudForge"), "{}", u.text);
    assert!(u.text.contains("no Add button"), "{}", u.text);
    assert!(!u.text.contains("turn on drop-ins for EML"), "must not tell player to turn on EML drop-ins: {}", u.text);

    // Mixed: ShroudForge-switched-off EML folders + regular unlisted Kiln mod.
    f.w("kiln/mods/extra-mod/kiln.mod.json", br#"{"id":"extra-mod","version":"1.0.0","apiVersion":"0.2"}"#);
    f.profile(
        serde_json::json!(false),
        serde_json::json!({"shroudforge": [{"id": "unifiedemltweaks", "version": "2.1.8", "path": "mods/unifiedemltweaks"}]}),
    );
    let r_mixed = build(&f.input());
    let u_mixed = finding(&r_mixed, "unlisted-mods");
    assert!(u_mixed.text.contains("kiln/mods/extra-mod"), "{}", u_mixed.text);
    assert!(u_mixed.text.contains("mods/rusty_core") && u_mixed.text.contains("mods/rusty_city"), "{}", u_mixed.text);
    assert!(u_mixed.text.contains("MODS > Mods > ShroudForge"), "{}", u_mixed.text);
    assert!(u_mixed.text.contains("Add it to the profile in the Library") || u_mixed.text.contains("add it to the profile in the Library"), "{}", u_mixed.text);

    // Server with 2 switched-off hand-placed EML folders uses consistent plural wording ("folders", "them", "copies").
    let mut srv_input = f.input();
    if let Some(inst) = srv_input.install.as_mut() {
        inst.kind = GameKind::Server;
        inst.exe = crate::game::SERVER_EXE.into();
    }
    let r_srv = build(&srv_input);
    let u_srv = finding(&r_srv, "unlisted-mods");
    assert!(
        u_srv.text.contains("remove the folders from mods/ and add them with Add mods so Kiln places its own copies switched on."),
        "{}",
        u_srv.text
    );
}

// (0.2.0-dev.33.17, MrIngramm) Windows' Compatibility-tab settings of the game folder's programs and the launcher:
// listed with their text and paths redacted; "run as administrator" is a finding that says what to untick.
#[test]
fn compat_layers_section_lists_the_game_folder_values() {
    use crate::compat_layers::{Layer, Scope};
    let f = Fx::healthy("compat-layers");
    let mut input = f.input();
    let sf = format!("{}/shroudforge/shroudforge.exe", f.game.display());
    let layer = |scope, path: &str, value: &str| Layer { scope, path: path.into(), value: value.into() };
    input.compat_layers = Some(Ok(vec![
        layer(Scope::AllUsers, &sf, "$ ~ RUNASADMIN WIN8RTM"),
        layer(Scope::User, r"C:\Windows\notepad.exe", "~ RUNASADMIN"),
        layer(Scope::User, &sf, "~ HIGHDPIAWARE RUNASADMIN"),
        layer(Scope::User, &format!("{}/enshrouded.exe", f.game.display()), "~ HIGHDPIAWARE"),
    ]));
    let r = build(&input);
    let s = &r.summary;
    let at = s.find("== Windows compatibility settings ==").unwrap_or_else(|| panic!("{s}"));
    let section: Vec<&str> = s[at..].lines().skip(1).take_while(|l| !l.is_empty()).collect();
    assert_eq!(section.len(), 3, "{s}");
    assert!(section[0].starts_with("HKCU (this account) ") && section[0].ends_with("Enshrouded/enshrouded.exe: ~ HIGHDPIAWARE"), "{s}");
    assert!(section[1].ends_with("Enshrouded/shroudforge/shroudforge.exe: ~ HIGHDPIAWARE RUNASADMIN  <- runs it as administrator"), "{s}");
    assert!(section[2].starts_with("HKLM (all users) ") && section[2].ends_with("shroudforge.exe: $ ~ RUNASADMIN WIN8RTM  <- runs it as administrator"), "{s}");
    assert!(!s.contains("notepad"), "only the game folder's programs and the launcher: {s}");
    assert!(!s.contains(&f.root.to_string_lossy().to_string()), "paths are redacted: {s}");
    let n = finding(&r, "compat-run-as-admin");
    assert_eq!(n.level, Level::Warning);
    assert!(n.text.contains("error 740") && n.text.contains("untick \"Run this program as an administrator\"")
        && n.text.contains("\"Change settings for all users\""), "{}", n.text);
    assert!(n.text.starts_with("Windows is set to run shroudforge.exe as administrator. "), "one program, named once: {}", n.text);
    assert!(!n.text.contains("The game runs without"), "the report does not know how the game runs: {}", n.text);
    assert!(!n.text.contains(&f.root.to_string_lossy().to_string()), "{}", n.text);

    // two programs: both named
    input.compat_layers = Some(Ok(vec![
        layer(Scope::User, &sf, "~ RUNASADMIN"),
        layer(Scope::User, &format!("{}/enshrouded.exe", f.game.display()), "$ ~ RunAsAdmin"),
    ]));
    let r = build(&input);
    let n = finding(&r, "compat-run-as-admin");
    assert!(n.text.starts_with("Windows is set to run enshrouded.exe and shroudforge.exe as administrator. "), "{}", n.text);

    // display settings only: listed, no finding
    input.compat_layers = Some(Ok(vec![layer(Scope::User, &sf, "~ HIGHDPIAWARE")]));
    let r = build(&input);
    assert!(r.summary.contains("shroudforge.exe: ~ HIGHDPIAWARE\n"), "{}", r.summary);
    assert!(!ids(&r).contains(&"compat-run-as-admin"));

    // none, unreadable, and not Windows (nothing given, no section)
    input.compat_layers = Some(Ok(vec![layer(Scope::User, r"C:\Windows\notepad.exe", "~ RUNASADMIN")]));
    assert!(build(&input).summary.contains("== Windows compatibility settings ==\nnone for the game folder's programs or the launcher\n"));
    input.compat_layers = Some(Err("HKCU: Windows error 5".into()));
    assert!(build(&input).summary.contains("== Windows compatibility settings ==\ncould not be read: HKCU: Windows error 5\n"));
    if !cfg!(windows) {
        input.compat_layers = None;
        assert!(!build(&input).summary.contains("== Windows compatibility settings =="));
    }
}

// ---------------------------------------------------------------- ShroudForge log: errors, warnings, a stopped runtime

#[test]
fn shroudforge_log_line_times_and_severities() {
    // 2026-12-19 16:46:44 UTC (KR-4HAR's stop)
    assert_eq!(sf_line_time("[E 2026-12-19 16:46:44,580 UTC] [runtime] stopped"), Some(1_797_698_804));
    assert_eq!(sf_line_time("  [I 1970-01-01 00:00:00,000 UTC] [x] y"), Some(0));
    assert_eq!(sf_line_time("[I 2026-12-19 16:46:44,580] [x] local time, no zone"), None);
    assert_eq!(sf_line_time("[I 2026-13-19 16:46:44,580 UTC] [x] month 13"), None);
    assert_eq!(sf_line_time("[INFO] ShroudForge bootstrap"), None);
    assert_eq!(sf_line_time("    at modules/x.rs:1:1"), None);
    assert_eq!(sf_line_time("[I ２026-12-19 16:46:44,580 UTC] wide digit"), None);
    assert!(sf_line_issue("[E 2026-12-19 16:46:44,580 UTC] [runtime] x"));
    assert!(sf_line_issue("[W 2026-12-19 16:46:28,109 UTC] [network] x"));
    assert!(sf_line_issue("[warn] older format"));
    assert!(sf_line_issue("[ERROR] older format"));
    assert!(!sf_line_issue("[I 2026-12-19 16:46:28,109 UTC] [network] error: in an info line"));
    assert!(!sf_line_issue("[Ex 2026] not a level"));
    assert!(!sf_line_issue("[WORLD] a channel"));
    let at = |state: serde_json::Value| sf_runtime_stopped_at(&state);
    assert_eq!(at(serde_json::json!({"mode": "failed", "runtime": "stopped", "updated": 1_797_698_804})), Some(1_797_698_804));
    assert_eq!(
        at(serde_json::json!({"mode": "failed", "runtime": "stopped", "updated": 1_797_699_000, "failure": {"time": 1_797_698_804}})),
        Some(1_797_698_804),
        "the failure's own time before the file's last write"
    );
    assert_eq!(at(serde_json::json!({"mode": "hosted", "runtime": "running", "updated": 1_797_698_804})), None);
    assert_eq!(at(serde_json::json!({"mode": "failed", "updated": 1_797_698_804})), None, "no stopped runtime, no time");
    assert_eq!(utc_time(1_797_698_804), "2026-12-19 16:46:44 UTC");
}

/// KR-4HAR (19 Dec 2026): ShroudForge's runtime stopped mid-game. The report kept 160 startup lines of
/// shroudforge-client.log, and none of what the runtime wrote in its last 20 s (two `[W]` lines among them): its last
/// kept line was 16 s before the stop.
#[test]
fn shroudforge_client_log_keeps_errors_warnings_and_the_lines_around_a_stopped_runtime() {
    let f = Fx::healthy("sf-client-log-stop");
    let mut log = String::from(
        "[E 2026-12-19 12:00:00,000 UTC] [some-mod] on_update: attempt to index a nil value EARLY_ERROR\n\
         [W 2026-12-19 14:00:00,000 UTC] [network] Steam P2P service is ready but no probe EARLY_WARNING\n",
    );
    for i in 0..(SF_STARTUP_MAX_LINES + 20) {
        log.push_str(&format!("[I 2026-12-19 16:00:00,000 UTC] [loader] ShroudForge startup line {i:04}\n"));
    }
    log.push_str(
        "[I 2026-12-19 16:40:00,000 UTC] [quiet-mod] QUIET_BEFORE_THE_WINDOW\n\
         [I 2026-12-19 16:46:28,207 UTC] [unified-tweaks-live] Terrain drop: native DLL not running, using the Lua method\n\
         [W 2026-12-19 16:46:42,366 UTC] [network] Steam P2P ready, no probe confirmed WINDOW_WARNING\n\
         [I 2026-12-19 16:46:42,366 UTC] [network] Network service is ready. Automatic Steam session acceptance is active\n\
         [I 2026-12-19 16:46:43,000 UTC] [chat] BobFriend: PRIVATE_CHAT_IN_THE_WINDOW\n\
         [I 2026-12-19 16:46:44,100 UTC] [network] connected to 203.0.113.42\n\
             CONTINUED_LINE_OF_THE_WINDOW\n\
         [I 2026-12-19 16:47:18,453 UTC] [flameborn-skills] skills: client event processing ready AFTER_THE_WINDOW\n",
    );
    f.w("shroudforge/logs/shroudforge-client.log", &log);

    let check = |state: serde_json::Value, stopped: bool| {
        f.w("kiln/state/shroudforge.json", state.to_string());
        let r = build(&f.input());
        let entry = file(&r, SF_CLIENT_LOG_FILE).expect("shroudforge-client.log in the zip");
        // errors and warnings from any time, startup words or not
        assert!(entry.contains("EARLY_ERROR") && entry.contains("EARLY_WARNING") && entry.contains("WINDOW_WARNING"), "{entry}");
        // the startup lines stay within their own cap, the newest kept
        assert!(entry.contains(&format!("line {:04}", SF_STARTUP_MAX_LINES + 19)) && !entry.contains("line 0000"), "{entry}");
        assert!(r.summary.contains("ShroudForge log: 160 startup lines in game/shroudforge/logs/shroudforge-client.log; 3 error or warning lines"), "{}", r.summary);
        // never private lines, never what comes well after the stop
        assert!(!entry.contains("PRIVATE_CHAT") && !entry.contains("BobFriend") && !entry.contains("203.0.113.42"), "{entry}");
        assert!(!entry.contains("AFTER_THE_WINDOW"), "{entry}");
        let window = ["Terrain drop: native DLL not running", "Network service is ready", "connected to <ip>", "CONTINUED_LINE_OF_THE_WINDOW", "QUIET_BEFORE_THE_WINDOW"];
        if stopped {
            for line in window {
                assert!(entry.contains(line), "{line:?} kept around the stop: {entry}");
            }
            assert!(r.summary.contains("lines from around when its runtime stopped (2026-12-19 16:46:44 UTC)"), "{}", r.summary);
            assert!(entry.contains("from 20 s before to 5 s after its runtime stopped at 2026-12-19 16:46:44 UTC"), "{entry}");
            // in file order: the window's lines after the startup lines
            let (a, b) = (entry.find(&format!("startup line {:04}", SF_STARTUP_MAX_LINES + 19)).unwrap(), entry.find("Terrain drop").unwrap());
            assert!(a < b, "{entry}");
        } else {
            for line in window {
                assert!(!entry.contains(line), "{line:?} only with a stopped runtime: {entry}");
            }
            assert!(!r.summary.contains("runtime stopped"), "{}", r.summary);
        }
        let body = entry.split_once('\n').map_or(entry, |(_, b)| b);
        assert!(body.len() <= SF_STARTUP_MAX_BYTES + SF_ISSUE_MAX_BYTES + SF_STOP_MAX_BYTES);
        assert!(body.lines().count() <= SF_STARTUP_MAX_LINES + SF_ISSUE_MAX_LINES + SF_STOP_MAX_LINES);
    };
    // Kiln 33.17's file: the stop is its last write
    check(serde_json::json!({"mode": "failed", "runtime": "stopped", "reason": "shroudforge_update faulted", "updated": 1_797_698_804, "pid": 412}), true);
    // 33.18 on: the failure's own time, whatever the file's last write
    check(serde_json::json!({"mode": "failed", "runtime": "stopped", "updated": 1_797_699_900, "pid": 412,
        "failure": {"call": "update", "how": "fault", "time": 1_797_698_804}}), true);
    // a runtime that runs: errors and warnings, no window
    check(serde_json::json!({"mode": "hosted", "runtime": "running", "updated": 1_797_698_804, "pid": 412}), false);
}

#[test]
fn shroudforge_client_log_reasons_keep_their_own_caps() {
    // many warnings never push the startup lines out, and each reason keeps its newest lines
    let mut raw = String::new();
    for i in 0..(SF_STARTUP_MAX_LINES + 10) {
        raw.push_str(&format!("[I 2026-12-19 16:00:00,000 UTC] [loader] ShroudForge startup line {i:04}\n"));
    }
    for i in 0..(SF_ISSUE_MAX_LINES * 3) {
        raw.push_str(&format!("[W 2026-12-19 16:10:00,000 UTC] [some-mod] a warning {i:04}\n"));
    }
    let sf = distill_sf_client_log(&raw, false, None, None);
    let count = |f: fn(SfKeep) -> bool| sf.lines.iter().filter(|(_, why)| f(*why)).count();
    assert_eq!(count(|k| k.startup), SF_STARTUP_MAX_LINES);
    assert_eq!(count(|k| k.issue), SF_ISSUE_MAX_LINES);
    assert_eq!(count(|k| k.stop), 0);
    assert!(sf.lines.iter().any(|(l, _)| l.ends_with(&format!("warning {:04}", SF_ISSUE_MAX_LINES * 3 - 1))));
    assert!(!sf.lines.iter().any(|(l, _)| l.ends_with("warning 0000")));
    assert!(sf.lines.iter().any(|(l, _)| l.ends_with("startup line 0010")) && !sf.lines.iter().any(|(l, _)| l.ends_with("startup line 0009")));
    assert_eq!(sf.omitted, 10 + SF_ISSUE_MAX_LINES * 2);
    // redaction keeps the same caps
    let out = finalize_sf_client_log(&sf, &Redactor::new(Some(HOME), Some("frostling"), None));
    assert_eq!((out.kept, out.startup, out.issues, out.stop), (SF_STARTUP_MAX_LINES + SF_ISSUE_MAX_LINES, SF_STARTUP_MAX_LINES, SF_ISSUE_MAX_LINES, 0));
    assert!(out.notable.as_deref().is_some_and(|n| n.contains("a warning")), "{:?}", out.notable);
}

#[test]
fn progress_step_formats_1_0_shroudforge_pass_and_data_decode_cleanly() {
    let mk = |step: crate::start_progress::ProgressStep| crate::start_progress::Progress {
        format: 1,
        pid: 42,
        kiln: Some("1.0.0".into()),
        side: Some("client".into()),
        started: "2026-12-24T12:00:00.000Z".into(),
        at_ms: 8500,
        state: "loading".into(),
        plan: vec!["early-plugins".into(), "mods".into()],
        steps: vec![step],
        why: None,
        world_ms: None,
    };

    // 1.0 ShroudForge pass inside early-plugins: no duplicate prefix or conflicting early-plugin count (3 of 5).
    let sf = mk(crate::start_progress::ProgressStep {
        id: "early-plugins".into(),
        label: "Running the early plugins".into(),
        detail: Some("Preparing the game's files: Alpha Stacker, 3 of 14".into()),
        done: Some(3),
        total: Some(5),
        ms: 900,
        took_ms: None,
        parts: vec![],
    });
    assert_eq!(progress_step(&sf).as_deref(), Some("Preparing the game's files: Alpha Stacker, 3 of 14"));

    // 1.0 game-data decode on step mods: single clean percentage line.
    let decode = mk(crate::start_progress::ProgressStep {
        id: "mods".into(),
        label: crate::start_progress::DATA_DECODE_LABEL.into(),
        detail: Some("62 %".into()),
        done: Some(0),
        total: Some(0),
        ms: 4000,
        took_ms: None,
        parts: vec![],
    });
    assert_eq!(progress_step(&decode).as_deref(), Some("Reading the game's data after an update: 62 %"));

    // Legacy 33.x detail ("ShroudForge") keeps its existing wording verbatim.
    let legacy = mk(crate::start_progress::ProgressStep {
        id: "early-plugins".into(),
        label: "Running the early plugins".into(),
        detail: Some("ShroudForge".into()),
        done: Some(3),
        total: Some(5),
        ms: 900,
        took_ms: None,
        parts: vec![],
    });
    assert_eq!(progress_step(&legacy).as_deref(), Some("Running the early plugins (ShroudForge, 3 of 5)"));
}
