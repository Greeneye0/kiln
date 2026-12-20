//! Launcher-only read of fixture state; no game process or player folders.
use kiln_manage::state::{BootJson, read_capabilities_for};
use serde_json::{Value, json};
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};

struct Fixture(PathBuf);
impl Fixture {
    fn new() -> Self {
        static N: AtomicU64 = AtomicU64::new(0);
        let p = std::env::temp_dir().join(format!("kiln-capability-state-{}-{}", std::process::id(), N.fetch_add(1, Ordering::Relaxed)));
        std::fs::create_dir_all(p.join("kiln/state")).unwrap();
        Self(p)
    }
    fn put(&self, value: &Value) {
        std::fs::write(self.0.join("kiln/state/capabilities.json"), serde_json::to_vec(value).unwrap()).unwrap();
    }
}
impl Drop for Fixture {
    fn drop(&mut self) { let _ = std::fs::remove_dir_all(&self.0); }
}
fn example(text: &str) -> (BootJson, Value) {
    let v: Value = serde_json::from_str(text).unwrap();
    (serde_json::from_value(v["boot"].clone()).unwrap(), v["capabilities"].clone())
}
const VERIFIED: &str = include_str!("../../../launcher/unit/fixtures/partial-mode/verified.json");

#[test]
fn capability_state_reads_verified_unverified_and_held_fixtures() {
    let dir = Fixture::new();
    for text in [VERIFIED, include_str!("../../../launcher/unit/fixtures/partial-mode/unverified.json"),
        include_str!("../../../launcher/unit/fixtures/partial-mode/holds.json")] {
        let (boot, caps) = example(text);
        dir.put(&caps);
        let got = read_capabilities_for(&dir.0, &boot).unwrap();
        assert_eq!(got.pid, boot.pid);
        assert_eq!(got.capabilities.len(), caps["capabilities"].as_array().unwrap().len());
    }
}

#[test]
fn capability_state_missing_malformed_and_future_format_are_unknown() {
    let dir = Fixture::new();
    let (boot, mut caps) = example(VERIFIED);
    assert!(read_capabilities_for(&dir.0, &boot).is_none());
    std::fs::write(dir.0.join("kiln/state/capabilities.json"), "{").unwrap();
    assert!(read_capabilities_for(&dir.0, &boot).is_none());
    caps["format"] = json!(2);
    dir.put(&caps);
    assert!(read_capabilities_for(&dir.0, &boot).is_none());
}

#[test]
fn capability_state_rejects_another_run_side_exe_and_missing_identity() {
    let dir = Fixture::new();
    let (boot, caps) = example(VERIFIED);
    for (key, value) in [("pid", json!(44)), ("side", json!("server")), ("kiln", json!("old")),
        ("generation", json!(0)), ("written", json!("2026-12-03T15:59:59Z")), ("written", json!("invalid")),
        ("exe", json!({"sha256":"b".repeat(64),"verified":true})), ("exe", json!({"sha256":"a".repeat(64),"verified":false}))] {
        let mut other = caps.clone(); other[key] = value;
        dir.put(&other);
        assert!(read_capabilities_for(&dir.0, &boot).is_none(), "{key}");
    }
    dir.put(&caps);
    let mut no_identity = boot.clone(); no_identity.exe = None;
    assert!(read_capabilities_for(&dir.0, &no_identity).is_none());
    let mut no_time = boot; no_time.written.clear();
    assert!(read_capabilities_for(&dir.0, &no_time).is_none());
}

#[test]
fn capability_state_needs_verification_even_when_both_files_omit_it() {
    let dir = Fixture::new();
    let (mut boot, mut caps) = example(include_str!("../../../launcher/unit/fixtures/partial-mode/reserved.json"));
    dir.put(&caps);
    let paired = read_capabilities_for(&dir.0, &boot).unwrap();
    assert_eq!(paired.capabilities[0].reason, "reserved");
    boot.exe.as_mut().unwrap().verified = Some(false);
    caps["exe"]["verified"] = json!(false);
    dir.put(&caps);
    assert_eq!(read_capabilities_for(&dir.0, &boot).unwrap().exe.verified, Some(false));
    boot.exe.as_mut().unwrap().verified = None;
    assert!(read_capabilities_for(&dir.0, &boot).is_none());
    caps["exe"].as_object_mut().unwrap().remove("verified");
    dir.put(&caps);
    assert!(read_capabilities_for(&dir.0, &boot).is_none());
}

#[test]
fn capability_state_preserves_unknown_codes_and_rejects_duplicate_names() {
    let dir = Fixture::new();
    let (boot, mut caps) = example(VERIFIED);
    caps["capabilities"][0]["state"] = json!("future");
    caps["capabilities"][0]["reason"] = json!("other-42");
    caps["capabilities"][0]["reasonText"] = json!("A future reason");
    dir.put(&caps);
    assert_eq!(read_capabilities_for(&dir.0, &boot).unwrap().capabilities[0].reason_text, "A future reason");
    let row = caps["capabilities"][0].clone();
    caps["capabilities"].as_array_mut().unwrap().push(row);
    dir.put(&caps);
    assert!(read_capabilities_for(&dir.0, &boot).is_none());
}

#[test]
fn capability_state_read_is_bounded() {
    let dir = Fixture::new();
    let (boot, mut caps) = example(VERIFIED);
    caps["capabilities"][0]["reasonText"] = json!("x".repeat(4 * 1024 * 1024));
    dir.put(&caps);
    assert!(read_capabilities_for(&dir.0, &boot).is_none());
}

/// Since 0.2.0-dev.32.17 boot.json and capabilities.json carry the boot's id: the pair is matched by it, not by their
/// second-resolution times. Older cores write none and keep the time rule above.
#[test]
fn capability_state_pairs_by_boot_id_when_present() {
    let dir = Fixture::new();
    let (mut boot, mut caps) = example(VERIFIED);
    let id = "0123456789abcdef0123456789abcdef";
    boot.boot_id = Some(id.into());
    boot.boot_started = Some("2026-12-03T15:59:55.250Z".into());
    caps["bootId"] = json!(id);
    caps["bootStarted"] = json!("2026-12-03T15:59:55.250Z");
    // boot.json rewritten later in the same run (a stop record): its `written` is after the report's
    boot.written = "2026-12-03T17:00:00Z".into();
    dir.put(&caps);
    let got = read_capabilities_for(&dir.0, &boot).expect("the same boot id pairs the files, whatever their times");
    assert_eq!(got.boot_id.as_deref(), Some(id));
    assert_eq!(got.boot_started.as_deref(), Some("2026-12-03T15:59:55.250Z"));
    // another boot's report (same pid under Wine, same second), a report without an id, and an id on the report alone
    let mut other = caps.clone();
    other["bootId"] = json!("fedcba9876543210fedcba9876543210");
    dir.put(&other);
    assert!(read_capabilities_for(&dir.0, &boot).is_none(), "another boot's id");
    let mut no_id = caps.clone();
    no_id.as_object_mut().unwrap().remove("bootId");
    dir.put(&no_id);
    assert!(read_capabilities_for(&dir.0, &boot).is_none(), "a report without the boot's id");
    let (old_boot, _) = example(VERIFIED);
    dir.put(&caps);
    assert!(read_capabilities_for(&dir.0, &old_boot).is_none(), "an id on the report alone is another boot's");
    // the other identity checks still apply with matching ids
    let mut wrong_pid = caps.clone();
    wrong_pid["pid"] = json!(44);
    dir.put(&wrong_pid);
    assert!(read_capabilities_for(&dir.0, &boot).is_none(), "pid");
}

#[test]
fn capability_state_modern_reports_need_a_usable_id_even_with_matching_seconds() {
    let dir = Fixture::new();
    let (old_boot, old_caps) = example(VERIFIED);
    let mut boot = old_boot.clone();
    boot.boot_started = Some("2026-12-03T15:59:55.250Z".into());
    let mut caps = old_caps.clone();
    caps["bootStarted"] = json!("2026-12-03T15:59:55.250Z");
    for (b, c) in [(&boot, &caps), (&boot, &old_caps), (&old_boot, &caps)] {
        dir.put(c);
        assert!(read_capabilities_for(&dir.0, b).is_none(), "modern identity unavailable is not legacy");
    }
    for id in ["short".to_owned(), "G".repeat(32), "A".repeat(32)] {
        boot.boot_id = Some(id.clone());
        caps["bootId"] = json!(id);
        dir.put(&caps);
        assert!(read_capabilities_for(&dir.0, &boot).is_none(), "malformed ids never pair");
    }
    dir.put(&old_caps);
    assert!(read_capabilities_for(&dir.0, &old_boot).is_some(), "genuine legacy pair still works");
}

/// boot.json's start, id and millisecond start reach the launcher (serialized as read; left out when absent).
#[test]
fn boot_identity_fields_round_trip() {
    let (mut boot, _) = example(include_str!("../../../launcher/unit/fixtures/partial-mode/dedicated.json"));
    let plain = serde_json::to_value(&boot).unwrap();
    assert!(plain.get("bootId").is_none() && plain.get("bootStarted").is_none(), "absent fields stay absent");
    boot.boot_id = Some("0123456789abcdef0123456789abcdef".into());
    boot.boot_started = Some("2026-12-03T15:59:55.250Z".into());
    let v = serde_json::to_value(&boot).unwrap();
    assert_eq!(v["bootId"], "0123456789abcdef0123456789abcdef");
    assert_eq!(v["bootStarted"], "2026-12-03T15:59:55.250Z");
    assert_eq!(v["started"], "2026-12-03T15:59:55Z", "boot.json's second-resolution start reaches the launcher too");
}
