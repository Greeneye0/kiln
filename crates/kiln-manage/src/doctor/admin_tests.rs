//! The admin fixes on a fake registry: what is found, the allowlist, plan checks, undo records, rollback. No real
//! registry is read or written here (the Windows registry code has its own test under a scratch HKCU key, win.rs).

use super::*;
use crate::report::Level;

const EXE: &str = r"C:\Program Files (x86)\Steam\steamapps\common\Enshrouded\enshrouded.exe";
const NOW: &str = "2026-12-12T20:00:00Z";

fn ids(s: &AdminScan) -> Vec<&str> {
    s.findings.iter().map(|f| f.id.as_str()).collect()
}

/// A registry with every setting the Doctor fixes, and neighbours it must leave alone.
fn messy() -> Fake {
    let mut r = Fake::default();
    r.put(IFEO, "Debugger", RegData::Sz(r"C:\Tools\vsjitdebugger.exe".into()));
    r.put(IFEO, "VerifierDlls", RegData::Sz("vfbasics.dll".into()));
    r.put(IFEO, "GlobalFlag", RegData::Sz("0x00000102".into()));
    r.put(IFEO, "MitigationOptions", RegData::Binary(vec![0, 0, 0, 0, 0, 2, 0, 0x10, 0, 0, 0, 0, 0, 0, 0, 0]));
    r.put(IFEO, "UseFilter", RegData::Dword(1));
    // a filter subkey for this exe, and one for another copy of the game (left alone)
    r.put(&format!(r"{IFEO}\f1"), "FilterFullPath", RegData::Sz(EXE.to_uppercase()));
    r.put(&format!(r"{IFEO}\f1"), "Debugger", RegData::Sz("other.exe".into()));
    r.put(&format!(r"{IFEO}\f2"), "FilterFullPath", RegData::Sz(r"D:\Copy\enshrouded.exe".into()));
    r.put(&format!(r"{IFEO}\f2"), "Debugger", RegData::Sz("keep.exe".into()));
    // another program's IFEO key
    r.put(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\other.exe", "Debugger", RegData::Sz("x".into()));
    r.put(LAYERS, EXE, RegData::Sz("~ RUNASADMIN WIN7RTM HIGHDPIAWARE".into()));
    r.put(LAYERS, r"D:\Copy\enshrouded.exe", RegData::Sz("~ WINXPSP3".into()));
    r.put(LAYERS, r"C:\Other\app.exe", RegData::Sz("~ WIN7RTM".into()));
    r.put(KNOWN_DLLS, "DINPUT8", RegData::Sz("dinput8.dll".into()));
    r.put(KNOWN_DLLS, "kernel32", RegData::Sz("kernel32.dll".into()));
    r
}

fn apply(r: &mut Fake, id: &str) -> (Exit, String, String) {
    let s = scan(&*r, EXE, &Choices::default()).unwrap();
    let f = s.findings.iter().find(|f| f.id == id).unwrap_or_else(|| panic!("{id} in {:?}", ids(&s)));
    let request = request_id();
    let plan = plan_for(&s, id, &f.token, EXE, &request).unwrap();
    let (code, why) = run_plan(&plan.to_bytes(), r, NOW);
    (code, why, request)
}

fn undo_plan(r: &Fake, record: &str) -> Vec<u8> {
    Plan::Undo { request: request_id(), record: record.into(), digest: read_record(r, record).map(|r| r.token()).unwrap_or_else(|| "0".repeat(64)) }.to_bytes()
}

#[test]
fn admin_scan_finds_each_allowlisted_setting_for_this_game_only() {
    let r = messy();
    let s = scan(&r, EXE, &Choices::default()).unwrap();
    assert!(s.supported);
    assert_eq!(ids(&s), ["ifeo-debugger", "ifeo-verifier", "knowndlls-dinput8", "mitigation-prefer-system32", "appcompat-layer"], "problems first");
    let dbg = &s.findings[0];
    assert_eq!(dbg.entries.iter().map(|e| (e.key.as_str(), e.data.text())).collect::<Vec<_>>(),
        [(IFEO, r"C:\Tools\vsjitdebugger.exe".to_string()), (&format!(r"{IFEO}\f1")[..], "other.exe".to_string())],
        "this exe's filter subkey, never another copy's");
    assert!(dbg.entries.iter().all(|e| e.after.is_none()));
    assert!(!dbg.lowers_protection);
    let verifier = &s.findings[1];
    let gf = verifier.entries.iter().find(|e| e.name == "GlobalFlag").unwrap();
    assert_eq!(gf.after, Some(RegData::Sz("0x00000002".into())), "the verifier bit goes, loader snaps stay");
    let layer = s.findings.iter().find(|f| f.id == "appcompat-layer").unwrap();
    assert_eq!(layer.level, Level::Warning);
    assert_eq!(layer.entries.len(), 1);
    assert_eq!(layer.entries[0].after, Some(RegData::Sz("~ HIGHDPIAWARE".into())), "display settings stay");
    assert_eq!(layer.args["flags"], "RUNASADMIN, WIN7RTM");
    let known = s.findings.iter().find(|f| f.id == "knowndlls-dinput8").unwrap();
    assert!(known.lowers_protection);
    assert_eq!(known.entries.len(), 1, "only the dinput8.dll entry");
    let ps = s.findings.iter().find(|f| f.id == "mitigation-prefer-system32").unwrap();
    assert!(ps.lowers_protection);
    assert_eq!(ps.entries[0].after, Some(RegData::Binary(vec![0, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0])), "other mitigations stay");
    // nothing found on a clean registry; a display-only layer is no finding
    let mut clean = Fake::default();
    clean.put(LAYERS, EXE, RegData::Sz("~ DISABLEDXMAXIMIZEDWINDOWEDMODE HIGHDPIAWARE".into()));
    clean.put(IFEO, "MitigationOptions", RegData::Qword(0x2 << PREFER_SYSTEM32_SHIFT));
    assert!(scan(&clean, EXE, &Choices::default()).unwrap().findings.is_empty(), "display flags only, PreferSystem32 off");
}

#[test]
fn admin_fix_changes_exactly_the_previewed_values_and_records_them_first() {
    let mut r = messy();
    let (code, why, request) = apply(&mut r, "ifeo-debugger");
    assert_eq!(code, Exit::Done, "{why}");
    assert_eq!(r.value(IFEO, "Debugger").unwrap(), None);
    assert_eq!(r.value(&format!(r"{IFEO}\f1"), "Debugger").unwrap(), None);
    assert_eq!(r.value(&format!(r"{IFEO}\f2"), "Debugger").unwrap(), Some(RegData::Sz("keep.exe".into())), "another copy's filter stays");
    assert_eq!(r.value(IFEO, "VerifierDlls").unwrap(), Some(RegData::Sz("vfbasics.dll".into())), "one action per plan");
    let recs = undo_records(&r).unwrap();
    assert_eq!(recs.len(), 1);
    assert_eq!((recs[0].id.as_str(), recs[0].action, recs[0].changes.len()), (request.as_str(), Action::IfeoDebugger, 2));
    assert_eq!(recs[0].changes[0].before, RegData::Sz(r"C:\Tools\vsjitdebugger.exe".into()));
    // the same request again is refused (a record exists)
    let s = scan(&r, EXE, &Choices::default()).unwrap();
    assert!(!ids(&s).contains(&"ifeo-debugger"));
    // undo puts both back and drops the record
    assert_eq!(run_plan(&undo_plan(&r, &request), &mut r, NOW).0, Exit::Done);
    assert_eq!(r.value(IFEO, "Debugger").unwrap(), Some(RegData::Sz(r"C:\Tools\vsjitdebugger.exe".into())));
    assert_eq!(r.value(&format!(r"{IFEO}\f1"), "Debugger").unwrap(), Some(RegData::Sz("other.exe".into())));
    assert!(undo_records(&r).unwrap().is_empty());
    assert_eq!(run_plan(&undo_plan(&r, &request), &mut r, NOW).0, Exit::Refused, "an undo runs once");
}

#[test]
fn admin_fix_refuses_a_value_that_changed_since_the_preview() {
    let mut r = messy();
    let s = scan(&r, EXE, &Choices::default()).unwrap();
    let f = s.findings.iter().find(|f| f.id == "knowndlls-dinput8").unwrap();
    let plan = plan_for(&s, &f.id, &f.token, EXE, &request_id()).unwrap();
    r.put(KNOWN_DLLS, "DINPUT8", RegData::Sz("DINPUT8.DLL".into()));
    let writes = r.writes;
    assert_eq!(run_plan(&plan.to_bytes(), &mut r, NOW).0, Exit::Refused);
    assert_eq!(r.writes, writes, "nothing written, not even the undo record");
    // a stale token is refused before any plan is made
    assert_eq!(plan_for(&scan(&r, EXE, &Choices::default()).unwrap(), "knowndlls-dinput8", &f.token, EXE, &request_id()).unwrap_err().code, ErrorCode::Conflict);
}

#[test]
fn admin_plan_outside_the_allowlist_is_refused() {
    let mut r = messy();
    let good = Plan::Apply { request: request_id(), action: Action::IfeoDebugger, exe: EXE.into(), expect: vec!["a".repeat(64)] };
    assert!(Plan::parse(&good.to_bytes()).is_ok());
    let bad: [&str; 9] = [
        // an action that does not exist
        r#"{"format":1,"op":"apply","request":"00000000000000000000000000000000","action":"set-run-key","exe":"C:\\G\\enshrouded.exe","expect":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}"#,
        // another program
        r#"{"format":1,"op":"apply","request":"00000000000000000000000000000000","action":"ifeo-debugger","exe":"C:\\G\\notepad.exe","expect":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}"#,
        // a relative or network path
        r#"{"format":1,"op":"apply","request":"00000000000000000000000000000000","action":"ifeo-debugger","exe":"enshrouded.exe","expect":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}"#,
        r#"{"format":1,"op":"apply","request":"00000000000000000000000000000000","action":"ifeo-debugger","exe":"\\\\host\\s\\enshrouded.exe","expect":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}"#,
        // caller-chosen keys, names or data are not fields of a plan
        r#"{"format":1,"op":"apply","request":"00000000000000000000000000000000","action":"ifeo-debugger","exe":"C:\\G\\enshrouded.exe","expect":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],"key":"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run"}"#,
        // no values named
        r#"{"format":1,"op":"apply","request":"00000000000000000000000000000000","action":"ifeo-debugger","exe":"C:\\G\\enshrouded.exe","expect":[]}"#,
        // another format, a bad request id, an undo with apply's fields
        r#"{"format":2,"op":"undo","request":"00000000000000000000000000000000","record":"00000000000000000000000000000000"}"#,
        r#"{"format":1,"op":"undo","request":"../../x","record":"00000000000000000000000000000000"}"#,
        r#"{"format":1,"op":"undo","request":"00000000000000000000000000000000","record":"00000000000000000000000000000000","action":"ifeo-debugger"}"#,
    ];
    for b in bad {
        let writes = r.writes;
        assert_eq!(run_plan(b.as_bytes(), &mut r, NOW).0, Exit::NotAllowed, "{b}");
        assert_eq!(r.writes, writes);
    }
    assert_eq!(run_plan(&vec![b' '; PLAN_MAX as usize + 1], &mut r, NOW).0, Exit::NotAllowed, "too large");
    // the second guard: only allowlisted places, names and data shapes
    assert!(allowed(IFEO, "Debugger", None));
    assert!(allowed(&format!(r"{IFEO}\f1"), "VerifierDlls", Some(&RegData::Sz("x".into()))));
    assert!(!allowed(&format!(r"{IFEO}\f1\deeper"), "Debugger", None));
    assert!(!allowed(IFEO, "UseFilter", None));
    assert!(!allowed(IFEO, "GlobalFlag", Some(&RegData::Binary(vec![1]))));
    assert!(!allowed(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "x", None));
    assert!(!allowed(LAYERS, r"C:\Other\app.exe", None));
    assert!(allowed(KNOWN_DLLS, "DINPUT8", Some(&RegData::Sz("dinput8.dll".into()))));
    assert!(!allowed(KNOWN_DLLS, "evil", Some(&RegData::Sz("evil.dll".into()))), "Undo never adds another KnownDLLs entry");
}

#[test]
fn admin_undo_refuses_a_value_changed_since_and_a_forged_record() {
    let mut r = messy();
    let (code, _, request) = apply(&mut r, "appcompat-layer");
    assert_eq!(code, Exit::Done);
    assert_eq!(r.value(LAYERS, EXE).unwrap(), Some(RegData::Sz("~ HIGHDPIAWARE".into())));
    // the player changed the setting since: Undo leaves it alone
    r.put(LAYERS, EXE, RegData::Sz("~ WIN8RTM".into()));
    let writes = r.writes;
    assert_eq!(run_plan(&undo_plan(&r, &request), &mut r, NOW).0, Exit::Refused);
    assert_eq!(r.writes, writes);
    // a record naming another key is never written back (the store is admin-only; this is the second guard)
    let forged = UndoRecord {
        format: 1,
        id: "f".repeat(32),
        action: Action::IfeoDebugger,
        at: NOW.into(),
        exe: EXE.into(),
        changes: vec![Kept { key: r"SOFTWARE\Microsoft\Windows\CurrentVersion\Run".into(), name: "x".into(), before: RegData::Sz("evil.exe".into()), after: None }],
    };
    r.put(&format!(r"{UNDO_KEY}\{}", forged.id), "record", RegData::Sz(serde_json::to_string(&forged).unwrap()));
    assert_eq!(run_plan(&undo_plan(&r, &forged.id), &mut r, NOW).0, Exit::NotAllowed);
    assert_eq!(r.value(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "x").unwrap(), None);
}

#[test]
fn admin_fix_that_fails_halfway_puts_back_what_it_wrote() {
    let mut r = messy();
    let s = scan(&r, EXE, &Choices::default()).unwrap();
    let f = s.findings.iter().find(|f| f.id == "ifeo-verifier").unwrap();
    assert_eq!(f.entries.len(), 2);
    let request = request_id();
    let plan = plan_for(&s, &f.id, &f.token, EXE, &request).unwrap();
    // the undo record and the first value are written, the second write fails
    r.fail_at = Some(r.writes + 2);
    let (code, _) = run_plan(&plan.to_bytes(), &mut r, NOW);
    assert_eq!(code, Exit::Failed);
    r.fail_at = None;
    assert_eq!(r.value(IFEO, "VerifierDlls").unwrap(), Some(RegData::Sz("vfbasics.dll".into())), "put back");
    assert_eq!(r.value(IFEO, "GlobalFlag").unwrap(), Some(RegData::Sz("0x00000102".into())));
    assert!(undo_records(&r).unwrap().is_empty(), "no record of a change that did not happen");
    // no undo record, no change
    r.fail_at = Some(r.writes);
    assert_eq!(run_plan(&plan_for(&scan(&r, EXE, &Choices::default()).unwrap(), "ifeo-verifier", &f.token, EXE, &request_id()).unwrap().to_bytes(), &mut r, NOW).0, Exit::Failed);
    r.fail_at = None;
    assert_eq!(r.value(IFEO, "VerifierDlls").unwrap(), Some(RegData::Sz("vfbasics.dll".into())));
}

#[test]
fn protection_choices_are_remembered_and_shown_quietly() {
    let root = std::env::temp_dir().join(format!("kiln-doctor-admin-choices-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    let dirs = crate::paths::DataDirs::at(&root);
    assert_eq!(remember(&dirs, Action::IfeoDebugger, true).unwrap_err().code, ErrorCode::InvalidArgument, "no choice for a normal repair");
    remember(&dirs, Action::KnowndllsDinput8, true).unwrap();
    let r = messy();
    let s = scan(&r, EXE, &read_choices(&dirs)).unwrap();
    let known = s.findings.iter().find(|f| f.id == "knowndlls-dinput8").unwrap();
    assert!(known.kept.is_some());
    assert_eq!(known.level, Level::Info, "kept: shown quietly, still listed");
    forget(&dirs, Action::KnowndllsDinput8).unwrap();
    assert!(scan(&r, EXE, &read_choices(&dirs)).unwrap().findings.iter().find(|f| f.id == "knowndlls-dinput8").unwrap().kept.is_none());
    let c = remember(&dirs, Action::MitigationPreferSystem32, false).unwrap();
    assert!(c.lowered.contains_key("mitigation-prefer-system32"));
    let _ = std::fs::remove_dir_all(&root);
}

#[test]
fn helper_outcomes_map_to_plain_results() {
    let ok = outcome(Elevated::Declined, Action::IfeoDebugger, "r", false).unwrap();
    assert_eq!(ok.state, "declined", "a No to Windows' prompt is not an error");
    assert_eq!(outcome(Elevated::Exited(0), Action::IfeoDebugger, "r", false).unwrap().state, "done");
    assert_eq!(outcome(Elevated::Exited(2), Action::IfeoDebugger, "r", false).unwrap_err().code, ErrorCode::Conflict);
    assert_eq!(outcome(Elevated::Exited(3), Action::IfeoDebugger, "r", true).unwrap_err().code, ErrorCode::Refused);
    assert_eq!(outcome(Elevated::Exited(4), Action::IfeoDebugger, "r", false).unwrap_err().code, ErrorCode::Permission);
    assert_eq!(outcome(Elevated::Exited(77), Action::IfeoDebugger, "r", false).unwrap_err().code, ErrorCode::Internal);
    assert_eq!(helper_main("fix", "plan.json"), Exit::NotAllowed as i32);
}

#[test]
fn game_exe_paths_are_local_full_paths_of_enshrouded_exe() {
    for ok in [EXE, r"D:\G\ENSHROUDED.EXE", r"\\?\C:\G\enshrouded.exe", "C:/G/enshrouded.exe"] {
        assert!(is_game_exe_path(ok), "{ok}");
    }
    for no in ["enshrouded.exe", r"\\server\share\enshrouded.exe", r"C:\G\enshrouded.exe.bak", r"C:\G\..\enshrouded.exe", "C:\\G\\x\u{0}\\enshrouded.exe", r"C:\G\enshrouded_server.exe"] {
        assert!(!is_game_exe_path(no), "{no}");
    }
}

#[test]
fn registry_data_keeps_64_bit_values_as_hex_text() {
    let q = RegData::Qword(PREFER_SYSTEM32_ON | 0x0000_0100_0000_0001);
    let json = serde_json::to_string(&q).unwrap();
    assert_eq!(json, r#"{"type":"qword","data":"0x1000010000000001"}"#);
    assert_eq!(serde_json::from_str::<RegData>(&json).unwrap(), q);
    // an older record with a plain number still reads
    assert_eq!(serde_json::from_str::<RegData>(r#"{"type":"qword","data":5}"#).unwrap(), RegData::Qword(5));
    assert!(serde_json::from_str::<RegData>(r#"{"type":"qword","data":"12"}"#).is_err());
}

#[test]
fn helper_requires_the_complete_preview_and_enabled_filter() {
    let mut r = messy();
    let s = scan(&r, EXE, &Choices::default()).unwrap();
    let f = &s.findings[0];
    let mut plan = plan_for(&s, &f.id, &f.token, EXE, &request_id()).unwrap();
    if let Plan::Apply { expect, .. } = &mut plan { expect.pop(); }
    assert_eq!(run_plan(&plan.to_bytes(), &mut r, NOW).0, Exit::Refused);
    assert_eq!(r.writes, 0);
    r.put(IFEO, "UseFilter", RegData::Dword(0));
    assert_eq!(candidates(&r, Action::IfeoDebugger, EXE).unwrap().len(), 1);
}

#[test]
fn appcompat_keeps_unrelated_flags_and_plain_fixes_cannot_remove_protections() {
    let mut r = messy();
    r.put(LAYERS, EXE, RegData::Sz("~ WIN7RTM OtherFlag".into()));
    assert_eq!(candidates(&r, Action::AppcompatLayer, EXE).unwrap()[0].after, Some(RegData::Sz("~ OtherFlag".into())));
    let mut record = UndoRecord {
        format: 1, id: request_id(), action: Action::IfeoDebugger, at: NOW.into(), exe: EXE.into(),
        changes: vec![Kept { key: KNOWN_DLLS.into(), name: "DINPUT8".into(), before: RegData::Sz("dinput8.dll".into()), after: None }],
    };
    r.delete(KNOWN_DLLS, "DINPUT8").unwrap();
    for action in [Action::IfeoDebugger, Action::AppcompatLayer] {
        record.action = action;
        r.put(&record_key(&record.id), "record", RegData::Sz(serde_json::to_string(&record).unwrap()));
        assert_eq!(run_plan(&undo_plan(&r, &record.id), &mut r, NOW).0, Exit::NotAllowed);
    }
}

#[test]
fn only_the_individually_approved_protection_crosses_uac() {
    let mut r = messy();
    let s = scan(&r, EXE, &Choices::default()).unwrap();
    for f in &s.findings {
        let plan = plan_for(&s, &f.id, &f.token, EXE, &request_id()).unwrap();
        let encoded = crate::hash::hex(&plan.to_bytes());
        for choice in ["fix", "undo", "knowndlls-dinput8", "mitigation-prefer-system32"] {
            let allowed = if f.lowers_protection { choice == f.id } else { choice == "fix" };
            assert_eq!(helper_plan(choice, &encoded).is_some(), allowed);
        }
    }
    let (_, _, id) = apply(&mut r, "ifeo-debugger");
    let undo = undo_plan(&r, &id);
    let mut rec = read_record(&r, &id).unwrap();
    rec.changes[0].before = RegData::Sz("different".into());
    r.put(&record_key(&id), "record", RegData::Sz(serde_json::to_string(&rec).unwrap()));
    assert_eq!(run_plan(&undo, &mut r, NOW).0, Exit::Refused);
    r.put(&format!(r"{IFEO}\f1"), "FilterFullPath", RegData::Sz(r"D:\Other\enshrouded.exe".into()));
    assert_eq!(run_plan(&undo_plan(&r, &id), &mut r, NOW).0, Exit::NotAllowed);
    assert_eq!(r.value(IFEO, "Debugger").unwrap(), None);
}

#[test]
fn every_action_round_trips_the_original_registry_and_preserves_absence() {
    for action in ACTIONS {
        let mut r = messy();
        let original = r.keys.clone();
        let (exit, why, id) = apply(&mut r, action.id());
        assert_eq!(exit, Exit::Done, "{why}");
        let plan = undo_plan(&r, &id);
        let rec = read_record(&r, &id).unwrap();
        assert_eq!(scan(&r, EXE, &Choices::default()).unwrap().undo[0].token, rec.token());
        if rec.changes.len() > 1 {
            r.fail_at = Some(r.writes + 1);
            assert_eq!(run_plan(&plan, &mut r, NOW).0, Exit::Failed);
            for c in &rec.changes {
                assert_eq!(r.value(&c.key, &c.name).unwrap(), c.after);
            }
            r.fail_at = None;
        }
        assert_eq!(run_plan(&plan, &mut r, NOW).0, Exit::Done);
        assert_eq!(r.keys, original, "{}", action.id());
    }
}

#[test]
fn a_partial_registry_read_is_neither_clean_nor_authority_to_change_a_subset() {
    let mut r = messy();
    let scan_before = scan(&r, EXE, &Choices::default()).unwrap();
    let f = scan_before.findings.iter().find(|f| f.id == "ifeo-verifier").unwrap();
    let plan = plan_for(&scan_before, &f.id, &f.token, EXE, &request_id()).unwrap();
    for value in ["GlobalFlag", "UseFilter", "FilterFullPath"] {
        r.unreadable = Some(value.into());
        assert!(scan(&r, EXE, &Choices::default()).is_err());
        assert_eq!(run_plan(&plan.to_bytes(), &mut r, NOW).0, Exit::Refused);
        assert_eq!(r.writes, 0);
    }
}

#[test]
fn appcompat_layer_covers_shroudforge_launcher_and_server_with_undo_and_allowlist() {
    let sf = r"C:\Program Files (x86)\Steam\steamapps\common\Enshrouded\shroudforge\shroudforge.exe";
    let srv = r"C:\Program Files (x86)\Steam\steamapps\common\Enshrouded\enshrouded_server.exe";
    let launcher = r"C:\Users\player\AppData\Local\Kiln Launcher\kiln-launcher.exe";
    let other_game = r"D:\Other\Enshrouded\shroudforge\shroudforge.exe";
    let utf16 = |s: &str| s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>();

    let mut r = Fake::default();
    r.put(LAYERS, sf, RegData::Sz("~ HIGHDPIAWARE RUNASADMIN".into()));
    r.put(LAYERS, launcher, RegData::Other { kind: 1, bytes: utf16("~ RUNASHIGHEST") });
    r.put(LAYERS, srv, RegData::Sz("$ ~ ELEVATECREATEPROCESS".into()));
    r.put(LAYERS, other_game, RegData::Sz("~ RUNASADMIN".into()));
    r.put(LAYERS, r"C:\Windows\notepad.exe", RegData::Sz("~ RUNASADMIN".into()));
    let original = r.keys.clone();

    let s = scan(&r, EXE, &Choices::default()).unwrap();
    assert_eq!(ids(&s), ["appcompat-layer"]);
    let f = &s.findings[0];
    assert_eq!(f.entries.len(), 3, "game dir's shroudforge, server, and launcher; never other game copy or notepad");
    assert_eq!(f.args["programs"], "enshrouded_server.exe, shroudforge.exe, kiln-launcher.exe");
    assert_eq!(f.args["flags"], "ELEVATECREATEPROCESS, RUNASADMIN, RUNASHIGHEST");
    assert!(f.title.contains("shroudforge.exe"), "{}", f.title);

    // Apply + Undo round-trips every entry including NUL-less REG_SZ Other
    let (exit, why, id) = apply(&mut r, "appcompat-layer");
    assert_eq!(exit, Exit::Done, "{why}");
    assert_eq!(r.value(LAYERS, sf).unwrap(), Some(RegData::Sz("~ HIGHDPIAWARE".into())));
    assert_eq!(r.value(LAYERS, launcher).unwrap(), None);
    assert_eq!(r.value(LAYERS, srv).unwrap(), None);
    assert_eq!(r.value(LAYERS, other_game).unwrap(), Some(RegData::Sz("~ RUNASADMIN".into())), "other copy untouched");
    assert!(scan(&r, EXE, &Choices::default()).unwrap().findings.is_empty());

    assert_eq!(run_plan(&undo_plan(&r, &id), &mut r, NOW).0, Exit::Done);
    assert_eq!(r.keys, original, "exact original bytes (including NUL-less Other) restored");

    // Allowlist guard checks
    assert!(allowed(LAYERS, sf, None));
    assert!(allowed(LAYERS, launcher, None));
    assert!(allowed(LAYERS, srv, None));
    assert!(!allowed(LAYERS, r"C:\Other\shroudforge.exe", None), "must be inside shroudforge\\");
    assert!(!allowed(LAYERS, r"\\server\share\kiln-launcher.exe", None), "no UNC");

    // Server exe scan checks appcompat-layer without erroring on client-only IFEO actions
    let mut rs = Fake::default();
    rs.put(LAYERS, srv, RegData::Sz("~ RUNASADMIN".into()));
    let ss = scan(&rs, srv, &Choices::default()).unwrap();
    assert_eq!(ids(&ss), ["appcompat-layer"]);
    let f = &ss.findings[0];
    let req = request_id();
    let plan = plan_for(&ss, "appcompat-layer", &f.token, srv, &req).unwrap();
    assert_eq!(run_plan(&plan.to_bytes(), &mut rs, NOW).0, Exit::Done);
    assert_eq!(rs.value(LAYERS, srv).unwrap(), None);
    assert_eq!(run_plan(&undo_plan(&rs, &req), &mut rs, NOW).0, Exit::Done);
    assert_eq!(rs.value(LAYERS, srv).unwrap(), Some(RegData::Sz("~ RUNASADMIN".into())));
}

/// Undo records written by the helper before 0.2.0-dev.33.18 (one value, the narrower rule: RUNASHIGHEST and `#`
/// stayed) are still undone exactly; a forged record that only looks old is still refused.
#[test]
fn appcompat_layer_undo_records_from_older_helpers_still_undo() {
    let legacy = |id: &str, before: RegData, after: Option<RegData>| UndoRecord {
        format: 1,
        id: id.into(),
        action: Action::AppcompatLayer,
        at: NOW.into(),
        exe: EXE.into(),
        changes: vec![Kept { key: LAYERS.into(), name: EXE.into(), before, after }],
    };
    let store = |r: &mut Fake, rec: &UndoRecord| {
        r.put(&record_key(&rec.id), "record", RegData::Sz(serde_json::to_string(rec).unwrap()));
    };

    // RUNASHIGHEST stayed under the old rule; the new one would take it too
    let id = "0123456789abcdef0123456789abcdef";
    let mut r = Fake::default();
    r.put(LAYERS, EXE, RegData::Sz("~ RUNASHIGHEST".into()));
    let rec = legacy(id, RegData::Sz("~ RUNASADMIN RUNASHIGHEST".into()), Some(RegData::Sz("~ RUNASHIGHEST".into())));
    store(&mut r, &rec);
    assert!(rec.valid(&r));
    assert_eq!(run_plan(&undo_plan(&r, id), &mut r, NOW).0, Exit::Done);
    assert_eq!(r.value(LAYERS, EXE).unwrap(), Some(RegData::Sz("~ RUNASADMIN RUNASHIGHEST".into())));

    // `#` was a flag to the old rule, so the value stayed as `#`
    let id = "fedcba9876543210fedcba9876543210";
    let mut r = Fake::default();
    r.put(LAYERS, EXE, RegData::Sz("#".into()));
    let rec = legacy(id, RegData::Sz("# WIN8RTM".into()), Some(RegData::Sz("#".into())));
    store(&mut r, &rec);
    assert_eq!(run_plan(&undo_plan(&r, id), &mut r, NOW).0, Exit::Done);
    assert_eq!(r.value(LAYERS, EXE).unwrap(), Some(RegData::Sz("# WIN8RTM".into())));

    // Neither rule allows these: a different "before" than the transition, another program, two values
    let bad = [
        legacy(id, RegData::Sz("~ HIGHDPIAWARE".into()), Some(RegData::Sz("~ RUNASADMIN".into()))),
        UndoRecord { changes: vec![Kept { key: LAYERS.into(), name: r"C:\Other\app.exe".into(), before: RegData::Sz("~ RUNASADMIN".into()), after: None }], ..legacy(id, RegData::Sz(String::new()), None) },
        UndoRecord {
            changes: vec![
                Kept { key: LAYERS.into(), name: EXE.into(), before: RegData::Sz("~ RUNASADMIN RUNASHIGHEST".into()), after: Some(RegData::Sz("~ RUNASHIGHEST".into())) },
                Kept { key: LAYERS.into(), name: EXE.to_uppercase(), before: RegData::Sz("~ WIN7RTM".into()), after: None },
            ],
            ..legacy(id, RegData::Sz(String::new()), None)
        },
    ];
    for rec in bad {
        assert!(!rec.valid(&Fake::default()), "{rec:?}");
    }
}

/// A layer value with a NUL inside is never offered: allowed() would refuse to write it back, so the helper could only
/// fail after the preview.
#[test]
fn appcompat_layer_skips_text_with_a_nul_inside() {
    let utf16 = |s: &str| s.encode_utf16().flat_map(u16::to_le_bytes).collect::<Vec<u8>>();
    let mut r = Fake::default();
    r.put(LAYERS, EXE, RegData::Other { kind: 1, bytes: utf16("~ RUNASADMIN \0X") });
    assert!(candidates(&r, Action::AppcompatLayer, EXE).unwrap().is_empty());
    r.put(LAYERS, EXE, RegData::Other { kind: 1, bytes: utf16("~ RUNASADMIN") });
    assert_eq!(candidates(&r, Action::AppcompatLayer, EXE).unwrap().len(), 1, "a NUL-less value without a NUL inside is fine");
}
