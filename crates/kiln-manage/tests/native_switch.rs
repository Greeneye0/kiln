//! A native mod's switch from the config page (config::set_native_switch) and an activation both rewrite native.json.
//! The switch takes the data folder's quick lock, as an activation and an add do, so neither loses the other's change.

use kiln_manage::config::{self, NativeModSwitch, NativeUserState};
use kiln_manage::paths::DataDirs;
use kiln_manage::quick;
use std::collections::BTreeMap;
use std::sync::mpsc;
use std::time::Duration;

fn on(v: bool) -> NativeModSwitch {
    NativeModSwitch { enabled: Some(v) }
}

#[test]
fn a_native_switch_waits_for_the_quick_lock_and_keeps_what_the_holder_wrote() {
    let root = std::env::temp_dir().join(format!("km-native-switch-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    let (dirs, cfg) = (DataDirs::at(root.join("data")), root.join("data/profiles/p/config"));
    std::fs::create_dir_all(&cfg).unwrap();
    config::write_native_state(&cfg, &NativeUserState { format: 1, mods: BTreeMap::from([("a.mod".to_owned(), on(true))]) }).unwrap();
    // an activation holds the data folder and is writing the profile's switches
    let held = quick::hold(&dirs).unwrap();
    let (done, finished) = mpsc::channel();
    let (d, c) = (dirs.clone(), cfg.clone());
    let switch = std::thread::spawn(move || {
        let r = config::set_native_switch(&d, &c, "b.mod", Some(false));
        done.send(()).unwrap();
        r
    });
    assert!(finished.recv_timeout(Duration::from_millis(500)).is_err(), "the switch waits for the activation");
    let mut st = config::read_native_state(&cfg).unwrap();
    st.mods.insert("c.mod".to_owned(), on(true));
    config::write_native_state(&cfg, &st).unwrap();
    drop(held);
    let written = switch.join().unwrap().unwrap();
    let want = BTreeMap::from([("a.mod".to_owned(), on(true)), ("b.mod".to_owned(), on(false)), ("c.mod".to_owned(), on(true))]);
    assert_eq!(written.mods, want, "both changes are in");
    assert_eq!(config::read_native_state(&cfg).unwrap().mods, want);
    // back to the profile's switch: the entry goes
    let back = config::set_native_switch(&dirs, &cfg, "b.mod", None).unwrap();
    assert!(!back.mods.contains_key("b.mod"));
    let _ = std::fs::remove_dir_all(&root);
}
