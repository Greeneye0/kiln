//! The player's choice about mod updates: `<data>/updates/choices.json`.
//!
//! Everything is off until the player switches it on:
//! - `automatic`: the main switch, "Update mods by themselves";
//! - `sharedToo`: the second switch, "Also mods that a server and its players need in the same version";
//! - `servers`: the servers whose own switch is on. A server's mods follow that switch, not the main one;
//! - `mods`: the choice per mod (`<kind>/<id>`). A mod with no entry is [`Choice::Ask`].
//!
//! A file that cannot be read, or that a newer Kiln wrote, switches nothing on ([`load`]). A newer one is never
//! written over; one that cannot be read is set aside (`choices.json.unreadable`) when the player changes something.

use crate::manifest::ModKind;
use crate::paths::DataDirs;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};
use std::path::PathBuf;

pub const FILE_NAME: &str = "choices.json";
pub const FORMAT: u32 = 1;

/// What the player wants for one mod.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Choice {
    /// The update installs itself, when every condition of [`super::auto`] holds.
    Automatic,
    /// The player presses Update.
    #[default]
    Ask,
    /// Stay on the version the profile has.
    Stay,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Choices {
    pub automatic: bool,
    pub shared_too: bool,
    pub servers: BTreeSet<String>,
    pub mods: BTreeMap<String, Choice>,
}

impl Choices {
    pub fn of(&self, kind: ModKind, id: &str) -> Choice {
        self.mods.get(&key(kind, id)).copied().unwrap_or_default()
    }

    pub fn server_on(&self, server: &str) -> bool {
        self.servers.contains(server)
    }
}

/// `<kind>/<id>`, the key of a mod in `choices.json`.
pub fn key(kind: ModKind, id: &str) -> String {
    format!("{}/{id}", kind.as_str())
}

/// Why the file's choices are not used.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum Trouble {
    /// A newer Kiln wrote it.
    Newer,
    /// Damaged, or it cannot be opened.
    Unreadable,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Loaded {
    /// With [`Loaded::trouble`]: everything off.
    pub choices: Choices,
    pub trouble: Option<Trouble>,
}

#[derive(Serialize, Deserialize)]
struct File {
    format: u32,
    #[serde(flatten)]
    choices: Choices,
}

/// `<data>/updates/choices.json`
pub fn path_of(dirs: &DataDirs) -> PathBuf {
    super::root_of(dirs).join(FILE_NAME)
}

/// The player's choices. No file: the defaults (everything off).
pub fn load(dirs: &DataDirs) -> Loaded {
    let off = |trouble| Loaded { choices: Choices::default(), trouble };
    let raw = match std::fs::read(path_of(dirs)) {
        Ok(raw) => raw,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return off(None),
        Err(_) => return off(Some(Trouble::Unreadable)),
    };
    let Ok(value) = serde_json::from_slice::<serde_json::Value>(raw.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&raw)) else {
        return off(Some(Trouble::Unreadable));
    };
    // the format first: a newer file may hold what this one cannot read
    if value.get("format").and_then(serde_json::Value::as_u64).is_some_and(|f| f > u64::from(FORMAT)) {
        return off(Some(Trouble::Newer));
    }
    match serde_json::from_value::<File>(value) {
        Ok(f) if f.format == FORMAT => Loaded { choices: f.choices, trouble: None },
        _ => off(Some(Trouble::Unreadable)),
    }
}

fn change(dirs: &DataDirs, f: impl FnOnce(&mut Choices)) -> Result<Choices> {
    let _lock = super::lock(dirs)?;
    let path = path_of(dirs);
    let loaded = load(dirs);
    match loaded.trouble {
        Some(Trouble::Newer) => {
            return Err(Error::new(ErrorCode::Unsupported,
                "A newer Kiln wrote your update settings, so this one leaves them alone. Update Kiln to change them."));
        }
        Some(Trouble::Unreadable) => {
            let aside = crate::util::with_suffix(&path, ".unreadable");
            std::fs::rename(&path, &aside).map_err(crate::util::io_at(&path, "setting aside"))?;
        }
        None => {}
    }
    let mut choices = loaded.choices;
    f(&mut choices);
    crate::util::write_json_atomic(&path, &File { format: FORMAT, choices: choices.clone() })?;
    Ok(choices)
}

/// The main switch.
pub fn set_automatic(dirs: &DataDirs, on: bool) -> Result<Choices> {
    change(dirs, |c| c.automatic = on)
}

/// The second switch: also mods that a server and its players need in the same version.
pub fn set_shared_too(dirs: &DataDirs, on: bool) -> Result<Choices> {
    change(dirs, |c| c.shared_too = on)
}

/// The switch of one server.
pub fn set_server(dirs: &DataDirs, server: &str, on: bool) -> Result<Choices> {
    change(dirs, |c| {
        if on {
            c.servers.insert(server.to_string());
        } else {
            c.servers.remove(server);
        }
    })
}

/// One mod's choice.
pub fn set_mod(dirs: &DataDirs, kind: ModKind, id: &str, choice: Choice) -> Result<Choices> {
    change(dirs, |c| match choice {
        Choice::Ask => {
            c.mods.remove(&key(kind, id));
        }
        _ => {
            c.mods.insert(key(kind, id), choice);
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Tmp(PathBuf);
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn tmp(tag: &str) -> (Tmp, DataDirs) {
        let root = std::env::temp_dir().join(format!("kiln-updates-choice-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        (Tmp(root.clone()), DataDirs::at(root))
    }

    fn put(dirs: &DataDirs, text: &str) {
        std::fs::create_dir_all(super::super::root_of(dirs)).unwrap();
        std::fs::write(path_of(dirs), text).unwrap();
    }

    #[test]
    fn everything_is_off_until_the_player_switches_it_on() {
        let (_t, dirs) = tmp("defaults");
        let l = load(&dirs);
        assert_eq!(l, Loaded::default());
        assert!(!l.choices.automatic && !l.choices.shared_too && !l.choices.server_on("s"));
        assert_eq!(l.choices.of(ModKind::Kiln, "anything"), Choice::Ask);
    }

    #[test]
    fn what_the_player_sets_is_read_back() {
        let (_t, dirs) = tmp("round-trip");
        set_automatic(&dirs, true).unwrap();
        set_shared_too(&dirs, true).unwrap();
        set_server(&dirs, "farm", true).unwrap();
        set_mod(&dirs, ModKind::Kiln, "glow", Choice::Automatic).unwrap();
        set_mod(&dirs, ModKind::Native, "glow", Choice::Stay).unwrap();
        let c = load(&dirs).choices;
        assert!(c.automatic && c.shared_too && c.server_on("farm") && !c.server_on("other"));
        // the same id under another kind is another mod
        assert_eq!((c.of(ModKind::Kiln, "glow"), c.of(ModKind::Native, "glow")), (Choice::Automatic, Choice::Stay));
        set_server(&dirs, "farm", false).unwrap();
        set_mod(&dirs, ModKind::Kiln, "glow", Choice::Ask).unwrap();
        let c = load(&dirs).choices;
        assert!(!c.server_on("farm") && !c.mods.contains_key("kiln/glow"), "ask is the default and is not stored");
        let v: serde_json::Value = serde_json::from_slice(&std::fs::read(path_of(&dirs)).unwrap()).unwrap();
        assert_eq!(v, serde_json::json!({"format": 1, "automatic": true, "sharedToo": true, "servers": [], "mods": {"native/glow": "stay"}}));
    }

    #[test]
    fn a_newer_or_unreadable_file_switches_nothing_on() {
        let (_t, dirs) = tmp("odd");
        for (text, trouble) in [
            (r#"{"format": 2, "automatic": true, "somethingNew": {}}"#, Trouble::Newer),
            (r#"{"format": 1, "automatic": "true"}"#, Trouble::Unreadable),
            (r#"{"format": 1, "automatic": true, "mods": {"kiln/glow": "always"}}"#, Trouble::Unreadable),
            (r#"{"automatic": true}"#, Trouble::Unreadable),
            (r#"{"format": 0, "automatic": true}"#, Trouble::Unreadable),
            (r#"{"format": "1", "automatic": true}"#, Trouble::Unreadable),
            (r#"[1, true]"#, Trouble::Unreadable),
            ("", Trouble::Unreadable),
            ("{\"format\": 1, \"automatic\": tr", Trouble::Unreadable),
        ] {
            put(&dirs, text);
            let l = load(&dirs);
            assert_eq!(l, Loaded { choices: Choices::default(), trouble: Some(trouble) }, "{text}");
        }
        // not a file at all
        std::fs::remove_file(path_of(&dirs)).unwrap();
        std::fs::create_dir(path_of(&dirs)).unwrap();
        assert_eq!(load(&dirs).trouble, Some(Trouble::Unreadable));
        // a byte order mark is no damage
        std::fs::remove_dir(path_of(&dirs)).unwrap();
        put(&dirs, "\u{feff}{\"format\": 1, \"automatic\": true}");
        assert!(load(&dirs).choices.automatic);
    }

    #[test]
    fn a_newer_file_is_never_written_over_and_a_damaged_one_is_kept_aside() {
        let (_t, dirs) = tmp("write");
        let newer = r#"{"format": 7, "automatic": true}"#;
        put(&dirs, newer);
        assert_eq!(set_automatic(&dirs, false).unwrap_err().code, ErrorCode::Unsupported);
        assert_eq!(std::fs::read_to_string(path_of(&dirs)).unwrap(), newer);
        put(&dirs, "damaged");
        let c = set_mod(&dirs, ModKind::Kiln, "glow", Choice::Stay).unwrap();
        assert!(!c.automatic);
        assert_eq!(load(&dirs).trouble, None);
        assert_eq!(std::fs::read_to_string(crate::util::with_suffix(&path_of(&dirs), ".unreadable")).unwrap(), "damaged");
    }
}
