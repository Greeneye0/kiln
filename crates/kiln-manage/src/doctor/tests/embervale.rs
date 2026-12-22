//! The Embervale Toolkit on synthetic DLLs ([`crate::engines::embervale_toolkit_in`] and `doctor/toolkit.rs`). Its marks
//! come from the texts of its program, not from its DLL, which was never read.

use super::*;
use crate::engines::{Engine, embervale_toolkit_in};
use crate::library::{DetectKind, detect};
use crate::pe::{ProxyKind, build_test_dll, classify_bytes, classify_proxy};

const FINDING: &str = "embervale-toolkit";
const PIPE: &str = r"\\.\pipe\EnshroudedBuildingCompanion";
const MAPPING: &str = r"Local\EmbervaleToolkitInGameWorldMap";

fn utf16(s: &str) -> Vec<u8> {
    s.encode_utf16().flat_map(u16::to_le_bytes).collect()
}

fn toolkit_dll() -> Vec<u8> {
    build_test_dll(&[], &utf16(PIPE))
}

fn plain_dll() -> Vec<u8> {
    build_test_dll(&[], b"nothing known")
}

#[test]
fn its_marks_name_it_in_ascii_and_utf16_under_both_of_its_names() {
    let mut n = 0;
    for name in ["winmm.dll", "powrprof.dll"] {
        for mark in [PIPE, MAPPING] {
            for bytes in [mark.as_bytes().to_vec(), utf16(mark)] {
                n += 1;
                let fx = Fx::new(&format!("embervale-marks-{n}"), Platform::Windows);
                fx.write(name, &build_test_dll(&[], &bytes));
                assert_eq!(classify_proxy(&fx.game.join(name)).unwrap().kind, ProxyKind::EmbervaleToolkit, "{name} {mark}");
                let t = embervale_toolkit_in(&fx.game).expect("the toolkit");
                assert_eq!((t.file.as_str(), t.sign), (name, None));
            }
        }
    }
}

#[test]
fn the_word_embervale_alone_is_no_mark() {
    // the game's own place name, and words that only speak of the toolkit
    for text in ["Embervale", "Embervale Toolkit", "embervale_mods", "dbghelp.dll.disabled-by-embervale", "EmbervaleTeleport"] {
        for bytes in [text.as_bytes().to_vec(), utf16(text)] {
            assert_eq!(classify_bytes(&build_test_dll(&[], &bytes)).kind, ProxyKind::Unknown, "{text}");
        }
    }
    // another author's mod with the island in its name stays a Greeneye mod
    let fx = Fx::new("embervale-greeneye", Platform::Windows);
    fx.write("mods/EmbervaleTeleport.dll", &build_test_dll(&["GreeneyeModStart"], b"EmbervaleTeleport"));
    let d = detect(&fx.game.join("mods/EmbervaleTeleport.dll")).unwrap();
    assert_eq!((d.kind, d.engine), (DetectKind::Greeneye, Some(Engine::Greeneye)));
}

#[test]
fn it_goes_before_the_loaders_its_dll_may_name_and_an_emf_loader_stays_emf() {
    let named = b"EmbervaleToolkit\0dinput8-chain.ini\0shroudlink\0EMF-LOADER-7d3c9f\0OptiScaler.ini\0dbghelp.dll";
    assert_eq!(classify_bytes(&build_test_dll(&[], named)).kind, ProxyKind::EmbervaleToolkit);
    assert_eq!(classify_bytes(&build_test_dll(&["emf_loader_identity"], named)).kind, ProxyKind::Emf);
}

#[test]
fn under_another_name_a_dll_with_its_marks_keeps_kilns_own_rules() {
    let fx = Fx::new("embervale-named", Platform::Windows);
    fx.write("winmm.dll", &toolkit_dll());
    fx.write("SomeMod.dll", &toolkit_dll());
    let d = detect(&fx.game.join("winmm.dll")).unwrap();
    assert_eq!((d.kind, d.engine), (DetectKind::Proxy, Some(Engine::EmbervaleToolkit)));
    assert!(d.reason.contains("Embervale Toolkit"), "{}", d.reason);
    let d = detect(&fx.game.join("SomeMod.dll")).unwrap();
    assert!(d.kind != DetectKind::Proxy && d.engine.is_none(), "{d:?}");
}

#[test]
fn an_unknown_dll_beside_its_folder_or_a_file_it_switched_off_is_probably_it() {
    let fx = Fx::new("embervale-signs", Platform::Windows);
    let found = || embervale_toolkit_in(&fx.game).map(|t| (t.file, t.sign));
    assert_eq!(found(), None);
    std::fs::create_dir_all(fx.game.join("embervale_mods")).unwrap();
    assert_eq!(found(), None, "the folder alone is not the toolkit");
    fx.write("winmm.dll", &plain_dll());
    assert_eq!(found(), Some(("winmm.dll".into(), Some("embervale_mods".into()))));
    std::fs::remove_dir(fx.game.join("embervale_mods")).unwrap();
    assert_eq!(found(), None, "an unknown DLL alone stays unknown");
    fx.write("dbghelp.dll.disabled-by-embervale", b"x");
    let sign = Some("dbghelp.dll.disabled-by-embervale".to_string());
    assert_eq!(found(), Some(("winmm.dll".into(), sign.clone())));
    std::fs::rename(fx.game.join("winmm.dll"), fx.game.join("powrprof.dll")).unwrap();
    assert_eq!(found(), Some(("powrprof.dll".into(), sign)));
    // a loader Kiln knows stays that loader, whatever lies beside it
    fx.write("powrprof.dll", &build_test_dll(&[], b"shrouded_engine_tweaks"));
    assert_eq!(found(), None);
}

#[test]
fn doctor_names_it_certain_and_probable_apart_and_offers_nothing() {
    let fx = Fx::new("embervale-finding", Platform::Windows);
    assert!(fx.finding(FINDING).is_none());
    fx.write("winmm.dll", &toolkit_dll());
    let f = fx.finding(FINDING).expect("the toolkit");
    assert_eq!(f.level, Level::Info, "no badge, nothing before Play");
    assert_eq!(serde_json::to_value(&f).unwrap()["check"], FINDING);
    assert!(f.fix.is_none() && !f.args.contains_key("reason") && !f.args.contains_key("sign"));
    assert_eq!(f.args["file"], "winmm.dll");
    assert_eq!(f.title, "The Embervale Toolkit is installed.");
    assert_eq!(f.text, "The Embervale Toolkit is in the game folder (winmm.dll). Nobody has tested it together with Kiln.");

    fx.write("winmm.dll", &plain_dll());
    std::fs::create_dir_all(fx.game.join("embervale_mods")).unwrap();
    let f = fx.finding(FINDING).expect("probably the toolkit");
    assert_eq!((f.args["reason"].as_str(), f.args["sign"].as_str()), ("probably", "embervale_mods"));
    assert_eq!(f.title, "The Embervale Toolkit is probably installed.");
    assert!(f.text.contains("Kiln does not know winmm.dll, and embervale_mods is next to it."), "{}", f.text);
}

/// A client whose live header is not Steam's, with no clean copy.
fn changed(name: &str) -> Fx {
    let fx = Fx::new(name, Platform::Windows);
    fx.steam_lists(b"steam's own header file", 64);
    fx.write(DATA_FILES[0], b"changed header, longer than steam's own one");
    fx.write(DATA_FILES[1], &[0u8; 64]);
    fx
}

#[test]
fn changed_game_data_names_it_as_the_likely_writer_only_while_no_other_is_known() {
    let fx = changed("embervale-data");
    let plain = fx.finding(MIXED_ID).expect("not Steam's");
    assert!(!plain.args.contains_key("toolkit"));

    fx.write("winmm.dll", &toolkit_dll());
    let f = fx.finding(MIXED_ID).unwrap();
    assert_eq!(
        (f.args["toolkit"].as_str(), f.args["toolkitWriter"].as_str(), f.args["toolkitFile"].as_str()),
        ("certain", "likely", "winmm.dll")
    );
    assert!(f.text.starts_with(&plain.text), "{}", f.text);
    assert!(f.text.contains("likely cause, though Kiln cannot tell who wrote them"), "{}", f.text);
    assert_eq!((f.level, f.fix.as_ref().unwrap().action.clone()), (plain.level, plain.fix.as_ref().unwrap().action.clone()));
    // the check before Play says the same
    assert_eq!(writer_before_play(&fx), "likely");

    // EML there too: the finding stays right whoever wrote them
    fx.write("dbghelp.dll", &eml_loader());
    let f = fx.finding(MIXED_ID).unwrap();
    assert_eq!(f.args["toolkitWriter"], "also");
    assert!(f.text.contains("change these files too") && !f.text.contains("likely cause"), "{}", f.text);
    assert_eq!(writer_before_play(&fx), "also");
    // EML alone
    std::fs::remove_file(fx.game.join("winmm.dll")).unwrap();
    let f = fx.finding(MIXED_ID).unwrap();
    assert!(!f.args.contains_key("toolkit") && !f.text.contains("Embervale Toolkit"), "{}", f.text);
}

#[test]
fn changed_game_data_beside_shroudforges_own_files_is_not_laid_on_it() {
    let fx = changed("embervale-data-sf");
    fx.write("winmm.dll", &toolkit_dll());
    fx.write("enshrouded.kfc.prepared.json", b"{}");
    let f = fx.finding(MIXED_ID).unwrap();
    assert_eq!(f.args["toolkitWriter"], "also", "{}", f.text);
    assert_eq!(writer_before_play(&fx), "also");
}

#[test]
fn changed_game_data_beside_the_profiles_own_data_mods_is_not_laid_on_it() {
    let fx = changed("embervale-data-mods");
    fx.write("winmm.dll", &toolkit_dll());
    assert_eq!(writer_before_play(&fx), "likely");
    // Kiln's own loaders write the files for these
    fx.profile_with_eml();
    let f = fx.finding(MIXED_ID).unwrap();
    assert_eq!(f.args["toolkitWriter"], "also", "{}", f.text);
    assert_eq!(writer_before_play(&fx), "also");
}

fn writer_before_play(fx: &Fx) -> String {
    let quick = quick::check(&fx.input(), std::time::Duration::from_secs(5));
    quick.findings.iter().find(|f| f.id == MIXED_ID).expect("before Play").args["toolkitWriter"].clone()
}

#[test]
fn changed_game_data_says_probably_when_only_the_folder_tells() {
    let fx = changed("embervale-data-probably");
    fx.write("powrprof.dll", &plain_dll());
    std::fs::create_dir_all(fx.game.join("embervale_mods")).unwrap();
    let f = fx.finding(MIXED_ID).unwrap();
    assert_eq!((f.args["toolkit"].as_str(), f.args["toolkitSign"].as_str()), ("probably", "embervale_mods"));
    assert!(f.text.contains("is probably in the game folder"), "{}", f.text);
}

#[test]
fn before_play_it_says_nothing_of_the_toolkit_once_the_time_is_up() {
    use std::time::{Duration, Instant};
    let fx = changed("embervale-data-late");
    let plain = fx.finding(MIXED_ID).expect("not Steam's");
    fx.write("winmm.dll", &toolkit_dll());
    // EML's loader, large enough to be read in several pieces
    let eml = build_test_dll(&[], &[b"EML_LOG_FILE_PATH".as_slice(), &vec![0; 3 << 20]].concat());
    fx.write("dbghelp.dll", &eml);
    let noted = |deadline| {
        let mut f = plain.clone();
        toolkit::note_game_data(&fx.game, false, &mut f, Some(deadline));
        f
    };
    // no time at all: not even whether it is there
    let f = noted(Instant::now());
    assert_eq!((&f.text, &f.args), (&plain.text, &plain.args));
    // the toolkit is found, the time runs out while EML's loader is read: nothing is said, not "the likely cause"
    loader_read::SLOW_DISK.set(Duration::from_millis(1500));
    let f = noted(Instant::now() + Duration::from_secs(1));
    loader_read::SLOW_DISK.set(Duration::ZERO);
    assert_eq!((&f.text, &f.args), (&plain.text, &plain.args));
    // with time enough it says what the page says
    let ample = || Instant::now() + Duration::from_secs(60);
    assert_eq!(noted(ample()).args["toolkitWriter"], "also");
    std::fs::remove_file(fx.game.join("dbghelp.dll")).unwrap();
    assert_eq!(noted(ample()).args["toolkitWriter"], "likely");
}

#[test]
fn the_support_report_names_it_and_what_it_switched_off() {
    let fx = Fx::new("embervale-report", Platform::Windows);
    let input = crate::report::ReportInput {
        game_dir: Some(fx.game.clone()),
        dirs: Some(DataDirs::at(fx.root.join("launcher"))),
        roots: Some(Vec::new()),
        redactor: Some(crate::report::Redactor::default()),
        ..Default::default()
    };
    assert!(crate::report::build(&input).findings.iter().all(|f| f.id != FINDING));
    fx.write("winmm.dll", &toolkit_dll());
    fx.write("dbghelp.dll.disabled-by-embervale", b"x");
    let report = crate::report::build(&input);
    let f = report.findings.iter().find(|f| f.id == FINDING).expect("named in the report");
    assert_eq!(f.level, Level::Info);
    assert_eq!(
        f.text,
        "The Embervale Toolkit is in the game folder (winmm.dll). Nobody has tested it together with Kiln. Renamed by it: \
         dbghelp.dll.disabled-by-embervale."
    );
}
