//! (0.2.0-dev.32.17) "Remove replaced versions" (the launcher's Settings > Mods & profiles > Library;
//! `removeReplacedVersions` in its `settings.json`, off by default): when an update or an import replaces a mod's version
//! in a profile, the version it left goes from the Library once nothing uses it. Off, the Library keeps every version
//! as before, and Clean up removes the unused ones by hand.
//!
//! Where: every add that puts mods into a profile ([`crate::quick`]'s placement: a dropped archive or folder, a Nexus
//! Mods install or update, a found mod added to the active profile, a Library-only drop put into a profile). Not "Use
//! <version>" in a mod's menu (the player picks among the versions the Library holds), a roll back or an Undo.
//!
//! What: per mod the update changed, the version it replaced and the earlier roll-back copies this update pushes
//! past `keepVersions`. Copies still kept within the count are untouched. Each candidate goes through the hardened
//! Clean up rule ([`crate::library::unused`]), read after the profile was saved and written
//! into the game: no profile (any of them, a saved pre-beta one too) and no game's profile file lists it, and no roll
//! back keeps it. A version `keepVersions` still keeps stays (`keepVersions` means what it did). The removal is Clean
//! up's ([`crate::library::remove_unused_of`]): never while a game, or a server that may read the version, runs.
//!
//! Never fails the update: what could not be removed stays in the Library, in [`Outcome::not_removed`] with its reason
//! and in one sentence for the player each. While the game runs (the game's profile file still lists the old version
//! until the next Play), nothing is removed and the sentence says so.

use crate::library::LibraryRef;
use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::quick::{AddedMod, ProfileChange};
use serde::{Deserialize, Serialize};
use std::path::Path;

/// The key in the launcher's `settings.json` (a boolean, absent = off).
pub const SETTING: &str = "removeReplacedVersions";

/// Where the player turns it on, as the sentences say it.
const WHERE: &str = "Settings > Mods & profiles > Library";

/// Is "Remove replaced versions" on (`removeReplacedVersions: true` in the launcher's `settings.json`)? Off when the file
/// or the key is missing, or the value is not a boolean.
pub fn enabled(dirs: &DataDirs) -> bool {
    crate::util::read_json::<serde_json::Value>(&dirs.settings()).ok().flatten()
        .and_then(|s| s.get(SETTING).and_then(serde_json::Value::as_bool))
        .unwrap_or(false)
}

/// A version an update left that stays in the Library, and why (one sentence, from the removal's error).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NotRemoved {
    pub entry: AddedMod,
    pub reason: String,
}

/// What [`Watch::finish`] did.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Outcome {
    /// The versions removed from the Library.
    pub removed: Vec<AddedMod>,
    /// The ones Clean up's rule allowed that could not be removed now (a game running, a file in use), with the reason.
    pub not_removed: Vec<NotRemoved>,
    /// One sentence for the player per version in `not_removed`.
    pub notices: Vec<String>,
}

/// The versions this update replaces and its changed mods' kept copies before the update; finished after placement.
#[derive(Debug, Clone)]
pub(crate) struct Watch {
    /// Each change's version before, with its name (read while it is surely in the Library).
    left: Vec<AddedMod>,
    /// Candidate discovery only: the hardened unused rule rechecks retention under its locks before deleting.
    kept_before: Vec<AddedMod>,
}

fn of(r: &AddedMod) -> LibraryRef {
    LibraryRef { kind: r.kind, id: r.id.clone(), version: r.version.clone(), hash: r.hash.clone() }
}

fn name_of(dirs: &DataDirs, r: &LibraryRef) -> String {
    crate::library::record(dirs, r).ok().and_then(|x| x.name).filter(|n| !n.trim().is_empty()).unwrap_or_else(|| r.id.clone())
}

fn named(dirs: &DataDirs, r: LibraryRef) -> AddedMod {
    let name = name_of(dirs, &r);
    AddedMod { kind: r.kind, id: r.id, version: r.version, hash: r.hash, name }
}

fn same(a: &AddedMod, b: &AddedMod) -> bool {
    a.kind == b.kind && a.id == b.id && a.version == b.version && a.hash == b.hash
}

impl Watch {
    /// Before the change is prepared: the versions `changes` replace (an entry of the same mod in another version or
    /// build; a mod new to the profile or switched on replaces none). None
    /// while the setting is off or nothing is replaced.
    pub(crate) fn start(dirs: &DataDirs, changes: &[ProfileChange]) -> Option<Watch> {
        if !enabled(dirs) {
            return None;
        }
        let mut left: Vec<AddedMod> = Vec::new();
        for c in changes {
            let Some(b) = c.before.as_ref().filter(|b| b.id == c.after.id && (b.version != c.after.version || b.hash != c.after.hash)) else { continue };
            let m = named(dirs, LibraryRef { kind: c.kind, id: b.id.clone(), version: b.version.clone(), hash: b.hash.clone() });
            if !left.iter().any(|x| same(x, &m)) {
                left.push(m);
            }
        }
        if left.is_empty() {
            return None;
        }
        let kept_before = Self::kept_of(dirs, &left);
        Some(Watch { left, kept_before })
    }

    fn kept_of(dirs: &DataDirs, left: &[AddedMod]) -> Vec<AddedMod> {
        let mut mods: Vec<(ModKind, &str)> = left.iter().map(|m| (m.kind, m.id.as_str())).collect();
        mods.sort();
        mods.dedup();
        let mut out = Vec::new();
        for (kind, id) in mods {
            for v in crate::kept::kept_versions(dirs, kind, id) {
                let m = named(dirs, LibraryRef { kind, id: id.to_string(), version: v.version, hash: v.hash });
                if !out.iter().any(|x| same(x, &m)) { out.push(m); }
            }
        }
        out
    }

    /// After the profile was saved (and, with the game closed, written into the game): removes what Clean up's rule
    /// allows of the versions directly replaced and the copies this update pushed past retention. `running`: the game runs, so its
    /// profile file still names the versions left: nothing is removed, and each one no roll back keeps gets a sentence.
    pub(crate) fn finish(self, dirs: &DataDirs, running: bool) -> Outcome {
        let mut finder = crate::proc::Finder::default();
        self.finish_with(dirs, running, &mut |dir, exe| finder.check(dir, exe))
    }

    /// [`Watch::finish`] with the process lookup given (tests).
    pub(crate) fn finish_with(
        self,
        dirs: &DataDirs,
        running: bool,
        find: &mut dyn FnMut(&Path, &str) -> crate::Result<Option<crate::proc::ProcessInfo>>,
    ) -> Outcome {
        let kept_now = Self::kept_of(dirs, &self.left);
        let mut candidates = self.left;
        for old in self.kept_before {
            if !kept_now.iter().any(|k| same(k, &old)) && !candidates.iter().any(|m| same(m, &old)) {
                candidates.push(old);
            }
        }
        let mut out = Outcome::default();
        if running {
            for m in candidates.into_iter().filter(|m| !kept_now.iter().any(|k| same(k, m))) {
                out.notices.push(format!("{} {} stays in your Library for now: the game is running. Clean up ({WHERE}) removes it once nothing uses it.",
                    m.name, m.version));
                out.not_removed.push(NotRemoved { entry: m, reason: "The game is running.".into() });
            }
            return out;
        }
        let refs: Vec<LibraryRef> = candidates.iter().map(of).collect();
        let report = crate::library::remove_unused_of(dirs, &refs, find);
        let find_named = |r: &LibraryRef| candidates.iter().find(|m| of(m) == *r).cloned().unwrap_or_else(|| named(dirs, r.clone()));
        for r in &report.removed {
            out.removed.push(find_named(r));
        }
        for f in report.failed {
            let m = find_named(&f.entry);
            let reason = f.error.message.trim().to_string();
            out.notices.push(format!("{} {} stays in your Library: {} Clean up ({WHERE}) can remove it later.", m.name, m.version,
                if reason.ends_with(['.', '!', '?']) { reason.clone() } else { format!("{reason}.") }));
            out.not_removed.push(NotRemoved { entry: m, reason });
        }
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::manifest::ModKind;
    use crate::game::{GameInstall, GameKind, PathMode, Platform};
    use crate::profile::ProfileMod;
    use crate::task::NoProgress;
    use std::path::PathBuf;

    struct Tmp(PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn put(root: &Path, rel: &str, data: &[u8]) {
        let p = root.join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(p, data).unwrap();
    }

    fn stacks(root: &Path, version: &str) -> PathBuf {
        let d = root.join(format!("src/stacks-{version}"));
        put(&d, "kiln.mod.json", format!(r#"{{ "id": "stacks", "name": "Big Stacks", "version": "{version}", "apiVersion": "0.2", "entryAssembly": "M.dll", "side": "both" }}"#).as_bytes());
        put(&d, "M.dll", format!("stacks {version}").as_bytes());
        d
    }

    /// A removal Clean up's rule allows but the removal refuses (here: a game runs from a folder the launcher knows)
    /// stays in the Library, in `not_removed` with the removal's reason and in one sentence; the update is not failed.
    #[test]
    fn a_removal_that_fails_is_said_softly_and_the_version_stays() {
        let t = std::env::temp_dir().join(format!("km-replaced-unit-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        std::fs::create_dir_all(&t).unwrap();
        let t = Tmp(t.canonicalize().unwrap());
        let dirs = DataDirs::at(t.0.join("data"));
        let game = t.0.join("game");
        put(&game, "enshrouded.exe", b"MZ");
        std::fs::create_dir_all(game.join("kiln")).unwrap();
        let g = GameInstall {
            id: "g-unit".into(), kind: GameKind::Client, path: game, exe: "enshrouded.exe".into(), app_id: crate::CLIENT_APP_ID,
            library: None, platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None,
            path_mode: PathMode::Copy, source: "manual".into(),
        };
        crate::game::write_record(&dirs, &g, None).unwrap();
        put(&dirs.root, "settings.json", br#"{ "keepVersions": 0 }"#);
        crate::quick::add_with(&dirs, &g, &[stacks(&t.0, "1.0.0")], false, &mut NoProgress).unwrap();
        let up = crate::quick::add_with(&dirs, &g, &[stacks(&t.0, "1.1.0")], false, &mut NoProgress).unwrap();
        assert!(up.removed_from_library.is_empty(), "the setting is off");
        let change = up.changes[0].clone();
        assert_eq!(change.before.as_ref().map(|b| b.version.as_str()), Some("1.0.0"));
        // off: no watch at all
        assert!(Watch::start(&dirs, std::slice::from_ref(&change)).is_none());
        put(&dirs.root, "settings.json", br#"{ "removeReplacedVersions": true, "keepVersions": 0 }"#);
        // a switch on of the same version replaces nothing
        let same = ProfileChange { kind: ModKind::Kiln, before: Some(ProfileMod { enabled: false, ..change.after.clone() }), after: change.after.clone() };
        assert!(Watch::start(&dirs, &[same]).is_none());
        let w = Watch::start(&dirs, std::slice::from_ref(&change)).expect("1.0.0 was replaced");
        let out = w.finish_with(&dirs, false, &mut |_, _| Ok(Some(crate::proc::ProcessInfo {
            pid: 7, name: "enshrouded.exe".into(), exe: None, cmdline: Vec::new(),
        })));
        assert!(out.removed.is_empty());
        assert_eq!(out.not_removed.len(), 1);
        assert_eq!((out.not_removed[0].entry.name.as_str(), out.not_removed[0].entry.version.as_str()), ("Big Stacks", "1.0.0"));
        assert!(out.not_removed[0].reason.contains("Close Enshrouded first"), "{:?}", out.not_removed);
        assert_eq!(out.notices.len(), 1);
        assert!(out.notices[0].starts_with("Big Stacks 1.0.0 stays in your Library: Close Enshrouded first"), "{}", out.notices[0]);
        assert!(out.notices[0].ends_with("Clean up (Settings > Mods & profiles > Library) can remove it later."), "{}", out.notices[0]);
        let versions: Vec<String> = crate::library::list(&dirs, Some(ModKind::Kiln)).unwrap()[0].versions.iter().map(|v| v.version.clone()).collect();
        assert_eq!(versions, ["1.1.0", "1.0.0"]);
        // with nothing running, the same watch removes it
        let w = Watch::start(&dirs, std::slice::from_ref(&change)).unwrap();
        let out = w.finish_with(&dirs, false, &mut |_, _| Ok(None));
        assert_eq!(out.removed.iter().map(|m| m.version.as_str()).collect::<Vec<_>>(), ["1.0.0"]);
        assert!(out.not_removed.is_empty() && out.notices.is_empty());
    }

    #[test]
    fn a_profile_save_during_removal_waits_and_cannot_restore_a_missing_reference() {
        let t = std::env::temp_dir().join(format!("km-replaced-race-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        std::fs::create_dir_all(&t).unwrap();
        let t = Tmp(t.canonicalize().unwrap());
        let dirs = DataDirs::at(t.0.join("data"));
        let game = t.0.join("game");
        put(&game, "enshrouded.exe", b"MZ");
        std::fs::create_dir_all(game.join("kiln")).unwrap();
        let g = GameInstall {
            id: "g-race".into(), kind: GameKind::Client, path: game, exe: "enshrouded.exe".into(), app_id: crate::CLIENT_APP_ID,
            library: None, platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None, steam_flavor: None,
            path_mode: PathMode::Copy, source: "manual".into(),
        };
        crate::game::write_record(&dirs, &g, None).unwrap();
        put(&dirs.root, "settings.json", br#"{ "keepVersions": 0 }"#);
        let first = crate::quick::add_with(&dirs, &g, &[stacks(&t.0, "1.0.0")], false, &mut NoProgress).unwrap();
        let mut stale = crate::profile::create(&dirs, "Delayed save", None).unwrap();
        stale.mods = crate::profile::get(&dirs, first.profile_id.as_deref().unwrap()).unwrap().mods;
        let up = crate::quick::add_with(&dirs, &g, &[stacks(&t.0, "1.1.0")], false, &mut NoProgress).unwrap();
        put(&dirs.root, "settings.json", br#"{ "removeReplacedVersions": true, "keepVersions": 0 }"#);
        let watch = Watch::start(&dirs, &up.changes).unwrap();
        std::thread::scope(|scope| {
            let (go, start) = std::sync::mpsc::channel();
            let (done, result) = std::sync::mpsc::channel();
            let dirs_ref = &dirs;
            let save = scope.spawn(move || {
                start.recv().unwrap();
                done.send(crate::profile::save(dirs_ref, &stale)).unwrap();
            });
            let mut go = Some(go);
            let out = watch.finish_with(&dirs, false, &mut |_, _| {
                if let Some(go) = go.take() {
                    go.send(()).unwrap();
                    assert!(matches!(result.recv_timeout(std::time::Duration::from_millis(100)),
                        Err(std::sync::mpsc::RecvTimeoutError::Timeout)), "save passed a deletion's reference lock");
                }
                Ok(None)
            });
            assert_eq!(out.removed.len(), 1);
            assert_eq!(result.recv_timeout(std::time::Duration::from_secs(5)).unwrap().unwrap_err().code, crate::ErrorCode::Conflict);
            save.join().unwrap();
        });
    }

    #[test]
    fn a_plugins_unhashed_extra_files_stay_in_the_library() {
        let t = std::env::temp_dir().join(format!("km-replaced-plugin-files-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        std::fs::create_dir_all(&t).unwrap();
        let t = Tmp(t);
        let dirs = DataDirs::at(t.0.join("data"));
        let prepared = t.0.join("prepared");
        put(&prepared, "P.dll", b"plugin fixture");
        let hash = crate::hash::sha256_file(&prepared.join("P.dll")).unwrap().0;
        let r = LibraryRef { kind: ModKind::Plugin, id: "plugin-fixture".into(), version: "1.0.0".into(), hash: hash.clone() };
        let record = serde_json::from_value(serde_json::json!({
            "format": 1, "kind": "plugin", "id": r.id, "version": r.version, "hash": hash,
            "imported": crate::util::now_rfc3339(), "size": 14, "file": "P.dll"
        })).unwrap();
        crate::library::commit_folder(&dirs, &prepared, record, &mut Default::default()).unwrap();
        let file = crate::library::path_of(&dirs, &r).unwrap();
        let settings = file.parent().unwrap().join("personal-settings.json");
        std::fs::write(&settings, b"player settings").unwrap();
        let report = crate::library::remove_unused_of(&dirs, &[r], &mut |_, _| Ok(None));
        assert!(report.removed.is_empty(), "{report:?}");
        assert!(file.is_file() && settings.is_file());
        assert_eq!(report.failed.len(), 1);
    }

    #[test]
    fn the_setting_is_read_from_the_launchers_settings() {
        let t = std::env::temp_dir().join(format!("km-replaced-setting-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&t);
        let t = Tmp(t);
        let dirs = DataDirs::at(t.0.join("data"));
        assert!(!enabled(&dirs), "no settings.json: off");
        for (text, on) in [(r#"{}"#, false), (r#"{"removeReplacedVersions": true}"#, true), (r#"{"removeReplacedVersions": false}"#, false),
                           (r#"{"removeReplacedVersions": 1}"#, false), ("not json", false)] {
            put(&dirs.root, "settings.json", text.as_bytes());
            assert_eq!(enabled(&dirs), on, "{text}");
        }
    }
}
