//! The one-time move of the stored update channel at the first stable release (`settings.json` `updateChannel`).
//!
//! Before 1.0 the choice called "Release" stored `"dev"`: the dev line was the release players had. With a stable release
//! (`STABLE_RELEASED`, launcher/src/api/channel.ts) "Release" is `"stable"` and `"dev"` is "Dev builds". So a `"dev"` stored
//! before then is that "Release" choice: the launcher's first start as a stable-release build writes it as `"stable"`, once,
//! and keeps `releaseChannelMoved` in the file, so a "Dev builds" chosen later stays. `"stable"`, `"beta"` and no value are
//! left as they are. It is written, not read through a rule, so every reader of the setting gives one answer.
//!
//! A launcher from before 1.0 reads `"stable"` as its stable line, which by then has the 1.0 releases, and drops
//! `releaseChannelMoved` when it saves settings: its "Release" is `"dev"` again, and is moved again on the way back.
use crate::commands::app::LauncherSettings;
use kiln_manage::Error;
use serde_json::Value;
use std::path::Path;

/// `STABLE_RELEASED` of the page: build.rs reads it out of launcher/src/api/channel.ts.
pub const STABLE_RELEASED: bool = matches!(env!("KILN_STABLE_RELEASED").as_bytes(), b"true");

/// The settings key that says the stored channel has been looked at ([`LauncherSettings::release_channel_moved`]).
const MOVED: &str = "releaseChannelMoved";

/// The start's step, once the data folder is this launcher's and before the page can ask anything. A failure is said in
/// launcher.log and tried again at the next start.
pub(crate) fn at_start(root: &Path) {
    let _write = crate::state::settings_write();
    match move_channel(&kiln_manage::paths::DataDirs::at(root).settings(), STABLE_RELEASED) {
        Ok(true) => crate::commands::app::launcher_log("update", "the update channel \"Release\" now follows the stable releases"),
        Ok(false) => {}
        Err(e) => crate::commands::app::launcher_log("update", &format!("the stored update channel could not be looked at: {}", e.message)),
    }
}

/// Looks at the settings file `settings` once, for a build with (`stable_released`) or without a stable release. Returns
/// whether the channel moved. A file that is not there has nothing to move; only the keys named here change.
fn move_channel(settings: &Path, stable_released: bool) -> Result<bool, Error> {
    if !stable_released {
        return Ok(false);
    }
    let Some(mut v) = kiln_manage::util::read_json::<Value>(settings)? else { return Ok(false) };
    let Some(o) = v.as_object_mut() else { return Ok(false) };
    if o.get(MOVED) == Some(&Value::Bool(true)) {
        return Ok(false);
    }
    let moved = o.get("updateChannel").and_then(Value::as_str) == Some("dev");
    if moved {
        o.insert("updateChannel".into(), "stable".into());
    }
    o.insert(MOVED.into(), true.into());
    kiln_manage::util::write_json_atomic(settings, &v)?;
    Ok(moved)
}

/// A settings save: what a stable-release build writes has been chosen since, so it is never moved. `file`: the settings
/// as they are now (the page's may be older, or may not carry the key).
pub(crate) fn keep_moved(settings: &mut LauncherSettings, file: Option<&LauncherSettings>, stable_released: bool) {
    settings.release_channel_moved |= stable_released || file.is_some_and(|f| f.release_channel_moved);
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Dir(std::path::PathBuf);
    impl Dir {
        fn new(name: &str, settings: Option<&str>) -> Dir {
            let d = std::env::temp_dir().join(format!("kiln-channel-move-{name}-{}", std::process::id()));
            let _ = std::fs::remove_dir_all(&d);
            std::fs::create_dir_all(&d).unwrap();
            if let Some(text) = settings {
                std::fs::write(d.join("settings.json"), text).unwrap();
            }
            Dir(d)
        }
        fn path(&self) -> std::path::PathBuf {
            self.0.join("settings.json")
        }
        fn value(&self) -> Value {
            serde_json::from_slice(&std::fs::read(self.path()).unwrap()).unwrap()
        }
        fn channel(&self) -> Option<String> {
            self.value().get("updateChannel").and_then(Value::as_str).map(str::to_string)
        }
    }
    impl Drop for Dir {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn a_dev_stored_before_the_stable_release_becomes_release_once() {
        let d = Dir::new("dev", Some(r#"{"updateChannel":"dev","savesKeep":7,"somethingNewer":{"a":1}}"#));
        assert!(move_channel(&d.path(), true).unwrap());
        // only the channel and the mark change; a newer launcher's keys stay
        assert_eq!(d.value(), serde_json::json!({"updateChannel":"stable","releaseChannelMoved":true,"savesKeep":7,"somethingNewer":{"a":1}}));
        // "Dev builds" chosen afterwards stays, at every later start
        let mut s = d.value();
        s["updateChannel"] = "dev".into();
        std::fs::write(d.path(), serde_json::to_vec(&s).unwrap()).unwrap();
        for _ in 0..2 {
            assert!(!move_channel(&d.path(), true).unwrap());
            assert_eq!(d.channel().as_deref(), Some("dev"));
        }
    }

    #[test]
    fn stable_beta_and_no_value_stay_and_are_marked() {
        for (name, stored) in [("stable", Some("stable")), ("beta", Some("beta")), ("none", None), ("other", Some("x"))] {
            let text = stored.map_or("{}".to_string(), |c| format!(r#"{{"updateChannel":"{c}"}}"#));
            let d = Dir::new(name, Some(&text));
            assert!(!move_channel(&d.path(), true).unwrap(), "{name}");
            assert_eq!(d.channel().as_deref(), stored, "{name}");
            // marked, so a "dev" chosen later is not taken for an old "Release"
            assert_eq!(d.value()["releaseChannelMoved"], true, "{name}");
        }
    }

    #[test]
    fn nothing_happens_before_a_stable_release_or_without_a_file() {
        let d = Dir::new("before", Some(r#"{"updateChannel":"dev"}"#));
        assert!(!move_channel(&d.path(), false).unwrap());
        assert_eq!(std::fs::read_to_string(d.path()).unwrap(), r#"{"updateChannel":"dev"}"#);
        let none = Dir::new("nofile", None);
        for released in [false, true] {
            assert!(!move_channel(&none.path(), released).unwrap());
            assert!(!none.path().exists());
        }
    }

    #[test]
    fn a_launcher_that_reads_the_moved_file_knows_the_value() {
        let d = Dir::new("old", Some(r#"{"updateChannel":"dev"}"#));
        move_channel(&d.path(), true).unwrap();
        // the settings type, and what a 0.2.0 launcher understands: "stable", "dev" and "beta"
        let s: LauncherSettings = kiln_manage::util::read_json(&d.path()).unwrap().unwrap();
        assert_eq!(s.update_channel.as_deref(), Some("stable"));
        assert!(s.release_channel_moved);
        use crate::game_start::channel;
        for version in ["1.0.0", "1.0.1", "0.2.0-dev.33.26"] {
            assert_eq!(channel(s.update_channel.as_deref(), "", version), "stable");
        }
    }

    #[test]
    fn a_save_after_a_stable_release_is_a_choice_that_stays() {
        let file = LauncherSettings { release_channel_moved: true, ..Default::default() };
        for (released, file, want) in [(false, None, false), (true, None, true), (false, Some(&file), true), (true, Some(&file), true)] {
            let mut page = LauncherSettings { update_channel: Some("dev".into()), ..Default::default() };
            keep_moved(&mut page, file, released);
            assert_eq!(page.release_channel_moved, want, "{released}");
        }
        // left out of the file while not moved
        assert!(serde_json::to_value(LauncherSettings::default()).unwrap().get("releaseChannelMoved").is_none());
    }

    #[test]
    fn the_flag_is_the_pages() {
        let ts = include_str!("../../src/api/channel.ts");
        assert!(ts.contains(&format!("export const STABLE_RELEASED = {STABLE_RELEASED};"))
            || ts.contains(&format!("export const STABLE_RELEASED: boolean = {STABLE_RELEASED};")));
    }
}
