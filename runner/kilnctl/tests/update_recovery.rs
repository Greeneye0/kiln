// SPDX-License-Identifier: MIT
//! Exercise the update command with stand-ins for systemd and SteamCMD. No Wine or game process.
#![cfg(target_os = "linux")]
use std::fs;
use std::os::unix::fs::PermissionsExt;
use std::path::PathBuf;
use std::process::Command;

struct Host(PathBuf);

impl Host {
    fn new(tag: &str) -> Self {
        let root = std::env::temp_dir().join(format!("kilnctl-{tag}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        fs::create_dir_all(root.join("kiln/instances")).unwrap();
        fs::create_dir_all(root.join("game/logs")).unwrap();
        fs::write(root.join("game/enshrouded_server.exe"), "MZ old").unwrap();
        fs::write(root.join("game/enshrouded_server.kfc"), "old").unwrap();
        fs::write(root.join("kiln/instances/test.toml"), "dir = \"~/game\"\n").unwrap();
        let host = Self(root);
        host.script("systemctl", r#"case "$2" in
is-active) echo "${STATE:-active}";;
stop) echo "$3" >> "$HOME/stops";;
start) echo "$3" >> "$HOME/starts"
       echo "LoadEcsScene to Run" >> "$HOME/game/logs/enshrouded_server.log";;
esac"#);
        host.script("steamcmd", "exit 8");
        host
    }

    fn script(&self, name: &str, script: &str) {
        let p = self.0.join(name);
        fs::write(&p, format!("#!/bin/sh\n{script}\n")).unwrap();
        fs::set_permissions(p, fs::Permissions::from_mode(0o755)).unwrap();
    }

    fn command(&self) -> Command {
        let mut c = Command::new(env!("CARGO_BIN_EXE_kilnctl"));
        c.env("HOME", &self.0).env("XDG_CONFIG_HOME", &self.0).env("XDG_STATE_HOME", &self.0)
            .env("KILN_DATA_DIR", self.0.join("data")).env("PATH", format!("{}:/usr/bin:/bin", self.0.display()));
        c
    }

    fn update(&self, state: &str, args: &[&str]) -> String {
        let out = self.command().args(["update", "test", "--no-port", "--timeout", "0"]).args(args).env("STATE", state).output().unwrap();
        assert!(!out.status.success(), "{out:?}");
        String::from_utf8(out.stderr).unwrap()
    }
}

impl Drop for Host {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

#[test]
fn update_recovery_requires_the_unchanged_installation() {
    let host = Host::new("changed");
    fs::create_dir(host.0.join("game/savegame")).unwrap();
    for change in ["echo half > game/enshrouded_server.kfc", "echo dll > game/steam_api64.dll", "rm game/enshrouded_server.exe"] {
        host.script("steamcmd", &format!("cd \"$HOME\"\n{change}\nexit 8"));
        let err = host.update("active", &[]);
        assert!(err.contains("steamcmd did not report success"), "{err}");
        assert!(!host.0.join("starts").exists(), "{err}");
        assert!(err.contains("stopped") && err.contains("kilnctl update test") && err.contains(".tar.gz"), "{err}");
    }
}

#[test]
fn update_recovery_never_starts_an_unreadable_update() {
    let host = Host::new("unreadable");
    host.script("steamcmd", "rm \"$HOME/game/enshrouded_server.exe\"\necho \"Success! App '2278520' fully installed.\"");
    let err = host.update("active", &[]);
    assert!(!host.0.join("starts").exists(), "{err}");
    assert!(err.contains("enshrouded_server.exe") && err.contains("kilnctl update test"), "{err}");
}

#[test]
fn update_recovery_only_restarts_a_running_server_unless_no_start() {
    let host = Host::new("unchanged");
    for (state, args) in [("inactive", &[][..]), ("deactivating", &[][..]), ("active", &["--no-start"][..])] {
        let err = host.update(state, args);
        assert!(err.contains("steamcmd did not report success"), "{err}");
        assert!(!host.0.join("starts").exists(), "{err}");
    }
    host.script("steamcmd", "echo \"Success! App '2278520' fully installed.\"");
    let out = host.command().args(["update", "test", "--no-port", "--timeout", "0"]).env("STATE", "deactivating").output().unwrap();
    assert!(out.status.success() && !host.0.join("starts").exists(), "{out:?}");
    host.script("steamcmd", "exit 8");
    let err = host.update("active", &[]);
    assert!(err.contains("steamcmd did not report success") && err.contains("started again"), "{err}");
    fs::create_dir(host.0.join("game/savegame")).unwrap();
    host.script("tar", "exit 2");
    let err = host.update("active", &[]);
    assert!(err.contains("tar failed") && err.contains("started again"), "{err}");
    assert_eq!(fs::read_to_string(host.0.join("starts")).unwrap(), "kiln@test.service\n".repeat(2));
}

#[test]
fn update_recovery_keeps_the_update_error_first_when_start_fails() {
    let host = Host::new("failed-start");
    host.script("systemctl", "case \"$2\" in is-active) echo active;; start) exit 4;; esac");
    let err = host.update("active", &[]);
    assert!(err.find("steamcmd did not report success").unwrap() < err.find("systemctl --user start").unwrap(), "{err}");
}

#[test]
fn gate_never_reuses_the_instances_own_prefix() {
    let host = Host::new("gate-prefix");
    fs::create_dir(host.0.join("game/kiln")).unwrap();
    fs::create_dir(host.0.join("game.gate.pfx")).unwrap();
    fs::write(host.0.join("game.gate.pfx/keep"), "instance").unwrap();
    fs::write(host.0.join("game/enshrouded_server.json"), "{}").unwrap();
    fs::write(host.0.join("kiln/instances/test.toml"), "dir = \"~/game\"\nprefix = \"~/game.gate.pfx\"\n").unwrap();
    let out = host.command().args(["gate", "test"]).output().unwrap();
    assert!(!out.status.success() && host.0.join("game.gate.pfx/keep").exists(), "{out:?}");
}

#[test]
fn gate_preflight_failure_does_not_stop_an_unrelated_unit() {
    let host = Host::new("gate-preflight");
    fs::write(host.0.join("kiln/instances/test.toml"), "dir = \"~/game\"\n[kiln]\nsource = \"~/absent\"\n").unwrap();
    fs::create_dir(host.0.join("game/kiln")).unwrap();
    fs::create_dir(host.0.join("game.pfx")).unwrap();
    fs::write(host.0.join("game/kiln/kiln.json"), "{}").unwrap();
    fs::write(host.0.join("game/enshrouded_server.json"), r#"{"queryPort":15637}"#).unwrap();
    let out = host.command().args(["gate", "test", "--tests", "registry-proof-test"]).env("STATE", "active").output().unwrap();
    let err = String::from_utf8_lossy(&out.stderr);
    assert!(err.contains("preflight failed"), "{out:?}");
    assert!(!host.0.join("stops").exists(), "no copy was started: {err}");
}

impl Host {
    // A new verified server build, so update copies it before it runs SteamCMD.
    fn cache(&self, build: u8) -> PathBuf {
        let exe = self.0.join("game/enshrouded_server.exe");
        fs::write(&exe, [b'M', b'Z', build]).unwrap();
        let sha = kiln_manage::util::sha256(&exe).unwrap();
        let records = self.0.join("game/kiln/sigdb/builds/server");
        fs::create_dir_all(&records).unwrap();
        fs::write(records.join(format!("{sha}.json")), r#"{"verified":true}"#).unwrap();
        let err = self.update("inactive", &[]);
        let cached = self.0.join(format!("kiln/exe-cache/{sha}.exe"));
        assert!(cached.is_file(), "{err}");
        cached
    }
}

#[test]
fn exe_cache_prunes_only_its_own_unlinked_server_copies() {
    let host = Host::new("owned");
    let dir = host.0.join("kiln/exe-cache");
    fs::create_dir(&dir).unwrap();
    let hand = dir.join(format!("{}.exe", "a".repeat(64)));
    fs::File::create(&hand).unwrap().set_modified(std::time::UNIX_EPOCH).unwrap();
    let linked = host.cache(0);
    fs::hard_link(&linked, host.0.join("keep")).unwrap();
    let sym = host.cache(1);
    fs::remove_file(&sym).unwrap();
    std::os::unix::fs::symlink(&hand, &sym).unwrap();
    let kept = host.cache(2);
    fs::write(kept.with_extension("kfc"), "manual").unwrap();
    let mine = host.cache(3);
    fs::write(&mine, "manual replacement").unwrap();
    let in_use = host.cache(4);
    fs::create_dir(host.0.join("second")).unwrap();
    fs::copy(&in_use, host.0.join("second/enshrouded_server.exe")).unwrap();
    fs::write(host.0.join("kiln/instances/second.toml"), "dir = \"~/second\"\n").unwrap();
    let old = host.cache(5);
    let newest = [host.cache(6), host.cache(7), host.cache(8)];
    for path in [hand, linked, sym, kept, mine, in_use].iter().chain(&newest) {
        assert!(path.symlink_metadata().is_ok(), "removed {}", path.display());
    }
    assert!(!old.exists(), "old managed copy stayed");
}

#[test]
fn exe_cache_keeps_everything_if_a_reader_or_an_unknown_build_needs_it() {
    let host = Host::new("busy-cache");
    let old = host.cache(0);
    host.cache(1);
    host.cache(2);
    let missing = host.0.join("kiln/instances/missing.toml");
    fs::write(&missing, "dir = \"~/missing\"\n").unwrap();
    host.cache(3);
    assert!(old.exists(), "missing instance exe");
    fs::write(&missing, "broken").unwrap();
    host.cache(4);
    assert!(old.exists(), "unreadable instance");
    fs::remove_file(missing).unwrap();
    // A second update holds its cached path across SteamCMD. Keep it there until our next copy is made.
    use std::io::{BufRead, BufReader};
    use std::process::Stdio;
    // SteamCMD gets /dev/null for stdin. Use a file to release it and bound the wait on test failure.
    host.script("steamcmd", r#"if [ "$PAUSE" = yes ]; then
    echo waiting
    i=0
    while [ ! -f "$HOME/release" ] && [ "$i" -lt 200 ]; do sleep 0.05; i=$((i+1)); done
fi
exit 8"#);
    let mut reader = host.command().args(["update", "test", "--no-port"]).env("STATE", "inactive").env("PAUSE", "yes")
        .stdout(Stdio::piped()).stderr(Stdio::null()).spawn().unwrap();
    let mut output = BufReader::new(reader.stdout.take().unwrap());
    assert!((&mut output).lines().any(|line| line.unwrap().trim() == "waiting"));
    host.cache(5);
    let kept = old.exists();
    assert!(reader.try_wait().unwrap().is_none(), "first update ended early");
    fs::write(host.0.join("release"), "").unwrap();
    reader.wait().unwrap();
    assert!(kept, "another command is using the cache");
    host.cache(6);
    assert!(!old.exists());
}

#[test]
fn exe_cache_does_not_break_a_link_or_prune_an_open_baseline() {
    let host = Host::new("baseline");
    let target = host.cache(0);
    let alias = target.with_file_name("baseline.exe");
    std::os::unix::fs::symlink(&target, &alias).unwrap();
    let open = host.cache(1);
    let reader = fs::File::open(&open).unwrap();
    for n in 2..=4 { host.cache(n); }
    assert!(open.exists(), "an external reader has the file open");
    assert!(alias.is_file(), "the alias must still resolve");
    drop(reader);
    fs::remove_file(alias).unwrap();
    host.cache(5);
    assert!(!open.exists() && !target.exists());
}
