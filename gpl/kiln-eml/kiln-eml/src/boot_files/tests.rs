// SPDX-License-Identifier: GPL-3.0-or-later
//! The reader's answers against the boot snapshot tool's for one archive: tools/bootsnap/tests/data/boot_files.json
//! (a synthetic game and what tools/bootsnap answers about it, written by boot_files_answers.py) and, when asked for,
//! a real game folder and the answers of the snapshot made from it.

use std::collections::HashMap;
use std::io::BufRead;
use std::path::{Path, PathBuf};
use std::time::Instant;

use serde_json::Value;

use super::table::{self, kiln_eml_boot_files_service};
use super::walk::{Field, Graph, Type};
use super::*;

const FIXTURE: &str =
    include_str!(concat!(env!("CARGO_MANIFEST_DIR"), "/../../../tools/bootsnap/tests/data/boot_files.json"));
const STEM: &str = "enshrouded_server";

struct Dir(PathBuf);

impl Dir {
    fn new(tag: &str) -> Self {
        let path = std::env::temp_dir().join(format!("kiln-boot-files-{}-{tag}", std::process::id()));
        let _ = std::fs::remove_dir_all(&path);
        std::fs::create_dir_all(&path).unwrap();
        Self(path)
    }
}

impl Drop for Dir {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn unhex(text: &str) -> Vec<u8> {
    (0..text.len() / 2).map(|i| u8::from_str_radix(&text[2 * i..2 * i + 2], 16).unwrap()).collect()
}

/// The fixture's game folder: its index and its resources.
fn game(tag: &str) -> (Dir, Value) {
    let fixture: Value = serde_json::from_str(FIXTURE).unwrap();
    let dir = Dir::new(tag);
    for name in ["kfc", "kfc_resources"] {
        std::fs::write(dir.0.join(format!("{STEM}.{name}")), unhex(fixture[name].as_str().unwrap())).unwrap();
    }
    (dir, fixture)
}

/// The type graph from the form tools/kfc/kfc/refl.py gives (the fixture's: there is no executable to read).
fn graph(types: &[Value]) -> Graph {
    let index: HashMap<&str, usize> = types.iter().enumerate().map(|(i, t)| (t["name"].as_str().unwrap(), i)).collect();
    let at = |v: &Value| v.as_str().and_then(|name| index.get(name).copied());
    let number = |v: &Value| v.as_u64().unwrap() as u32;
    let types = types
        .iter()
        .map(|t| {
            let mut node = Type::new(
                t["name"].as_str().unwrap().into(),
                number(&t["hash"]),
                number(&t["size"]),
                number(&t["count"]),
                number(&t["kind"]) as u8,
                at(&t["inner"]),
            );
            for f in t["fields"].as_array().into_iter().flatten() {
                node.own.push(Field {
                    name: f["name"].as_str().unwrap().into(),
                    ty: at(&f["type"]),
                    offset: number(&f["offset"]),
                });
            }
            for v in t["values"].as_array().into_iter().flatten() {
                node.values.push((v["name"].as_str().unwrap().into(), v["value"].as_u64().unwrap() as i64));
            }
            node
        })
        .collect();
    Graph::new(types).unwrap()
}

fn open(dir: &Path, fixture: &Value) -> BootFiles {
    let files = archive::files(dir, STEM);
    let which = files.which;
    BootFiles::with(graph(fixture["types"].as_array().unwrap()), Archive::open(&files).unwrap(), which)
}

/// What differs between the reader's answer to one of the tool's questions and the tool's answer; None when equal.
/// Values are compared as compact JSON, so members, their order and every number count.
fn differs(files: &mut BootFiles, line: &Value) -> Option<String> {
    let query = line["q"].as_str().unwrap();
    let answer = files.query(query);
    let expect = line["expect"].as_str().unwrap();
    match (&answer, expect) {
        (Answer::NotFound(_), "not_found") | (Answer::Unavailable(_), "unavailable") | (Answer::Invalid, "invalid") => {
            None
        }
        (Answer::Ok { envelope, value_bytes }, "ok") => {
            let got: Value = match serde_json::from_str(envelope) {
                Ok(got) => got,
                Err(e) => return Some(format!("{query}: not JSON ({e})")),
            };
            for member in ["resourceId", "typeHash", "part"] {
                if got[member] != line[member] {
                    return Some(format!("{query}: {member} {} for {}", got[member], line[member]));
                }
            }
            let (got_text, want_text) = (got["value"].to_string(), line["value"].to_string());
            if got_text != want_text {
                let at = got_text.bytes().zip(want_text.bytes()).take_while(|(a, b)| a == b).count();
                let from = at.saturating_sub(60);
                let part = |t: &str| String::from_utf8_lossy(&t.as_bytes()[from..t.len().min(at + 60)]).into_owned();
                return Some(format!("{query}: value differs at byte {at}: {:?} for {:?}", part(&got_text), part(&want_text)));
            }
            let value_at = envelope.find("\"value\":").map(|i| i + 8);
            let measured = value_at.map(|from| envelope.len() - from - 1);
            (measured != Some(*value_bytes)).then(|| format!("{query}: value_bytes {value_bytes} for {measured:?}"))
        }
        _ => Some(format!("{query}: expected {expect}, got {answer:?}")),
    }
}

/// A record read from the files is the same bytes as the snapshot's: each number as Python's json writes it (the
/// expected texts are `json.dumps` of the same doubles). [`differs`] parses both sides, so it cannot see this.
#[test]
fn a_number_is_written_as_the_snapshot_writes_it() {
    let numbers = [
        (1e-8, "1e-08"),
        (f64::from(1e-8_f32), "9.99999993922529e-09"),
        (-2.5e-7, "-2.5e-07"),
        (1e-5, "1e-05"),
        (f64::from(3e-5_f32), "2.9999999242136255e-05"),
        (1e-4, "0.0001"),
        (0.1, "0.1"),
        (100.0, "100.0"),
        (-0.0, "-0.0"),
        (1e15, "1000000000000000.0"),
        (1e16, "1e+16"),
        (1.5e300, "1.5e+300"),
    ];
    for (number, text) in numbers {
        assert_eq!(walk::json_text(&Value::from(number)).unwrap(), text);
    }
    // inside a record, and whole numbers and text as before
    let record = serde_json::json!({ "a": [1e-8, 7, -3], "b": "1e-8" });
    assert_eq!(walk::json_text(&record).unwrap(), r#"{"a":[1e-08,7,-3],"b":"1e-8"}"#);
}

#[test]
fn the_answers_are_the_snapshot_tools() {
    let (dir, fixture) = game("answers");
    let mut files = open(&dir.0, &fixture);
    let lines = fixture["answers"].as_array().unwrap();
    assert!(lines.len() > 60, "the fixture holds its questions");
    let wrong: Vec<String> = lines.iter().filter_map(|line| differs(&mut files, line)).collect();
    assert!(wrong.is_empty(), "{} of {} answers differ:\n{}", wrong.len(), lines.len(), wrong.join("\n"));
    // asked a second time, from what is held, the answers are the same
    let again: Vec<String> = lines.iter().rev().filter_map(|line| differs(&mut files, line)).collect();
    assert!(again.is_empty(), "{}", again.join("\n"));
}

/// Every value is the snapshot's, byte for byte: [`differs`] parses both sides, so a number written another way (`1e-8`
/// for the snapshot's `1e-08`) shows only here. The fixture's lines are the tool's own text.
#[test]
fn the_values_are_the_snapshots_bytes() {
    let (dir, fixture) = game("bytes");
    let mut files = open(&dir.0, &fixture);
    let value = |text: &str| text.split_once("\"value\":").and_then(|(_, v)| v.strip_suffix('}')).unwrap().to_string();
    let mut numbers = false;
    for line in FIXTURE.lines().filter(|l| l.starts_with("{\"q\":") && l.contains(",\"expect\":\"ok\",")) {
        let line = line.strip_suffix(',').unwrap_or(line);
        let query = serde_json::from_str::<Value>(line).unwrap()["q"].as_str().unwrap().to_string();
        let want = value(line);
        match files.query(&query) {
            Answer::Ok { envelope, .. } => assert_eq!(value(&envelope), want, "{query}"),
            other => panic!("{query}: {other:?}"),
        }
        numbers |= want.contains("[1e-08,1e-05,0.0001,-0.0,1000000000000000.0,1e+16,1.5e+300]");
    }
    assert!(numbers, "the fixture holds the numbers serde_json writes another way");
}

fn listing(dir: &Path) -> Vec<(String, u64, std::time::SystemTime)> {
    let mut out: Vec<_> = std::fs::read_dir(dir)
        .unwrap()
        .map(|e| {
            let e = e.unwrap();
            let meta = e.metadata().unwrap();
            (e.file_name().to_string_lossy().into_owned(), meta.len(), meta.modified().unwrap())
        })
        .collect();
    out.sort();
    out
}

#[test]
fn the_backup_pair_is_read_when_a_loader_patched_the_files() {
    let (dir, fixture) = game("backup");
    let path = |name: &str| dir.0.join(format!("{STEM}.{name}"));
    // what another loader leaves: the originals beside them, and a patched pair of the same build
    std::fs::copy(path("kfc"), path("kfc.bak")).unwrap();
    std::fs::copy(path("kfc_resources"), path("kfc_resources.bak")).unwrap();
    let noise = vec![0x5a; std::fs::metadata(path("kfc_resources")).unwrap().len() as usize];
    std::fs::write(path("kfc_resources"), noise).unwrap();
    let before = listing(&dir.0);
    let mut files = open(&dir.0, &fixture);
    assert!(files.which().contains("originals"), "{}", files.which());
    let line = fixture["answers"].as_array().unwrap().iter().find(|l| l["q"] == "item:Material_T1_Wood_Logs").unwrap();
    assert_eq!(differs(&mut files, line), None);
    assert_eq!(listing(&dir.0), before, "the reader writes nothing and changes nothing");

    // a backup of another build is not the game's data any more: the installed pair is read
    let mut old = std::fs::read(path("kfc.bak")).unwrap();
    let at = 0x10 + u32::from_le_bytes(old[0x10..0x14].try_into().unwrap()) as usize;
    old[at] ^= 1;
    std::fs::write(path("kfc.bak"), old).unwrap();
    let chosen = archive::files(&dir.0, STEM);
    assert!(chosen.which.contains("another game build"), "{}", chosen.which);
    assert_eq!((chosen.index, chosen.resources), (path("kfc"), path("kfc_resources")));
}

/// `index` with one more chunk of resources: what a loader's own output lists over the files it was built from.
fn with_one_more_chunk(index: &[u8]) -> Vec<u8> {
    let number = |at: usize| u32::from_le_bytes(index[at..at + 4].try_into().unwrap()) as usize;
    let (place, count) = (0x88, number(0x8c));
    let table = place + number(place);
    let (from, rows) = (table + 20 * (count - 1), &index[table..table + 20 * count]);
    let mut more = [number(from), number(from + 4), number(from + 8), number(from + 12), number(from + 16)];
    (more[0], more[3]) = (more[0] + more[1], more[3] + more[4]);
    let mut out = index.to_vec();
    out.extend_from_slice(rows);
    more.iter().for_each(|&n| out.extend_from_slice(&(n as u32).to_le_bytes()));
    out[place..place + 4].copy_from_slice(&((index.len() - place) as u32).to_le_bytes());
    out[place + 4..place + 8].copy_from_slice(&(count as u32 + 1).to_le_bytes());
    out
}

#[test]
fn a_backup_built_over_the_installed_files_is_no_original() {
    let (dir, _) = game("backup-over");
    let path = |name: &str| dir.0.join(format!("{STEM}.{name}"));
    let mut live = std::fs::read(path("kfc")).unwrap();
    // the synthetic game's second container lists a content it does not have: none, as a real index would say
    let containers = 0x18 + u32::from_le_bytes(live[0x18..0x1c].try_into().unwrap()) as usize;
    live[containers + 16 + 8..containers + 32].fill(0);
    let over = with_one_more_chunk(&live);
    std::fs::write(path("kfc"), &live).unwrap();
    std::fs::write(path("kfc.bak"), &over).unwrap();
    std::fs::copy(path("kfc_resources"), path("kfc_resources.bak")).unwrap();
    let chosen = archive::files(&dir.0, STEM);
    assert!(chosen.which.contains("was made from them with changes"), "{}", chosen.which);
    assert_eq!((chosen.index, chosen.resources), (path("kfc"), path("kfc_resources")));
    // the other way round, as every loader leaves it: the backup
    std::fs::write(path("kfc"), &over).unwrap();
    std::fs::write(path("kfc.bak"), &live).unwrap();
    let chosen = archive::files(&dir.0, STEM);
    assert_eq!((chosen.index, chosen.resources), (path("kfc.bak"), path("kfc_resources.bak")));
}

#[test]
fn files_that_change_or_do_not_belong_together_are_refused() {
    let (dir, fixture) = game("mixed");
    let resources = dir.0.join(format!("{STEM}.kfc_resources"));
    let bytes = std::fs::read(&resources).unwrap();
    let line = |query: &str| fixture["answers"].as_array().unwrap().iter().find(|l| l["q"] == query).unwrap();

    // a loader appends to the resource file between the opening and the first read
    let mut files = open(&dir.0, &fixture);
    std::fs::write(&resources, [&bytes[..], b"more"].concat()).unwrap();
    for query in ["item:Material_T1_Wood_Logs", "names:items", "names:resources/keen::ItemInfo", "names:templates/Health"] {
        let answer = files.query(query);
        assert!(matches!(&answer, Answer::Unavailable(why) if why.contains("changed while it was read")), "{query}: {answer:?}");
    }
    // opened after it, the longer file is as good as any
    let mut files = open(&dir.0, &fixture);
    assert_eq!(differs(&mut files, line("item:Material_T1_Wood_Logs")), None);
    assert_eq!(differs(&mut files, line("names:items")), None);

    // half a copy
    std::fs::write(&resources, &bytes[..bytes.len() / 2]).unwrap();
    let why = Archive::open(&archive::files(&dir.0, STEM)).err().unwrap();
    assert!(why.contains("enshrouded_server.kfc_resources is shorter than enshrouded_server.kfc says"), "{why}");

    // an executable of another build: one type's layout is another
    std::fs::write(&resources, &bytes).unwrap();
    let archive = Archive::open(&archive::files(&dir.0, STEM)).unwrap();
    let item = kinds::fnv1a32(kinds::ITEM);
    let same: HashMap<u32, u32> = archive.layouts().collect();
    assert!(same.len() > 5 && same.contains_key(&item));
    assert_eq!(fits(&archive, STEM, |hash| same.get(&hash).map(|&layout| (kinds::ITEM, layout))), Ok(()));
    assert_eq!(fits(&archive, STEM, |_| None), Ok(()), "a type the executable does not have is no proof");
    let why = fits(&archive, STEM, |hash| same.get(&hash).map(|&layout| (kinds::ITEM, layout ^ u32::from(hash == item))));
    let why = why.unwrap_err();
    assert!(why.contains("of another version of the game than enshrouded_server.exe (1 kind(s)"), "{why}");
    assert!(why.contains("keen::ItemInfo is one"), "{why}");
}

#[test]
fn with_little_room_the_answers_are_the_same() {
    let (dir, fixture) = game("little-room");
    let mut files = open(&dir.0, &fixture);
    let lines = fixture["answers"].as_array().unwrap();
    let all: Vec<String> = lines.iter().filter_map(|line| differs(&mut files, line)).collect();
    assert!(all.is_empty(), "{}", all.join("\n"));
    let whole = files.held_bytes();
    // room for some types but not for all: a type used later pushes out another and is read again when it is asked for
    let mut files = open(&dir.0, &fixture);
    files.archive.held_max = whole - 1;
    for line in lines.iter().chain(lines.iter().rev()) {
        assert_eq!(differs(&mut files, line), None);
        assert!(files.held_bytes() < whole, "{} of {whole}", files.held_bytes());
    }
    assert!(files.held_bytes() > 0);
}

#[test]
fn a_damaged_or_missing_game_is_said_and_never_panics() {
    let (dir, fixture) = game("damaged");
    let resources = dir.0.join(format!("{STEM}.kfc_resources"));
    let mut bytes = std::fs::read(&resources).unwrap();
    // the first chunk is not what was packed
    bytes[4..64].fill(0x5a);
    std::fs::write(&resources, &bytes).unwrap();
    let mut files = open(&dir.0, &fixture);
    let ask = |files: &mut BootFiles| -> Vec<Answer> {
        ["item:Material_T1_Wood_Logs", "names:items", "material:StoneRough", "names:resources/keen::ItemInfo"]
            .iter()
            .map(|q| files.query(q))
            .collect()
    };
    let answered = ask(&mut files);
    assert!(answered.iter().all(|a| matches!(a, Answer::Unavailable(why) if why.contains("chunk 0"))), "{answered:?}");
    let read = files.read_bytes();
    assert_eq!(ask(&mut files), answered);
    assert_eq!(files.read_bytes(), read, "a chunk that cannot be read is tried once");
    drop(files);

    let why = BootFiles::open(&dir.0, STEM).err().unwrap();
    assert!(why.contains("enshrouded_server.exe could not be read"), "{why}");
    std::fs::write(dir.0.join(format!("{STEM}.exe")), b"MZ not a game").unwrap();
    let why = BootFiles::open(&dir.0, STEM).err().unwrap();
    assert!(why.contains("type list could not be read"), "{why}");
    let index = dir.0.join(format!("{STEM}.kfc"));
    std::fs::write(&index, b"KFC4 and then nothing").unwrap();
    let why = BootFiles::open(&dir.0, STEM).err().unwrap();
    assert!(why.contains("enshrouded_server.kfc could not be read"), "{why}");
}

#[test]
fn a_kind_the_data_cannot_give_is_empty_and_says_why() {
    let (dir, fixture) = game("empty-kind");
    let mut types = fixture["types"].as_array().unwrap().clone();
    types.retain(|t| t["name"] != "keen::SkillTreeResource");
    let files = archive::files(&dir.0, STEM);
    let mut files = BootFiles::with(graph(&types), Archive::open(&files).unwrap(), files.which);
    let Answer::NotFound(why) = files.query("skill:0x00000001") else { panic!("not found") };
    assert!(why.contains("keen::SkillTreeResource is not in the game's reflection"), "{why}");
    let Answer::Ok { envelope, .. } = files.query("names:skills") else { panic!("an empty list") };
    assert!(envelope.ends_with("\"value\":{\"names\":[]}}"), "{envelope}");
}

#[test]
fn the_c_table_opens_answers_and_closes() {
    let table = kiln_eml_boot_files_service(1);
    assert!(!table.is_null() && kiln_eml_boot_files_service(2).is_null());
    // SAFETY: the table is a static.
    let table = unsafe { &*table };
    assert_eq!(table.struct_size as usize, std::mem::size_of::<table::KilnEmlBootFilesV1>());
    let mut message = [0 as std::ffi::c_char; 32];
    let game = std::ffi::CString::new("/no/such/folder").unwrap();
    let stem = std::ffi::CString::new(STEM).unwrap();
    // SAFETY: two NUL-terminated strings and a buffer of the length given.
    let handle = unsafe { (table.open)(game.as_ptr(), stem.as_ptr(), message.as_mut_ptr(), message.len()) };
    assert!(handle.is_null());
    // SAFETY: the reader ends its message with a NUL inside the buffer.
    let said = unsafe { std::ffi::CStr::from_ptr(message.as_ptr()) }.to_str().unwrap();
    assert!(said.starts_with("enshrouded_server.exe could not"), "{said}");
    assert_eq!(said.len(), message.len() - 1, "a long reason is cut to the buffer");
    // SAFETY: a null handle is allowed.
    unsafe { (table.close)(std::ptr::null_mut()) };
}

/// The proof over a real game (run by hand: `cargo test -- --ignored --nocapture real_game`):
/// KILN_BOOT_GAME a game folder, KILN_BOOT_ANSWERS the answers of the snapshot made of it
/// (`boot_files_answers.py snapshot <dir> <file>`), KILN_BOOT_STEM the executable's name without .exe.
#[test]
#[ignore = "needs a game folder and its snapshot"]
fn real_game_equals_its_snapshot() {
    let var = |name: &str| std::env::var(name).unwrap_or_else(|_| panic!("{name} is not set"));
    let stem = std::env::var("KILN_BOOT_STEM").unwrap_or_else(|_| STEM.into());
    let peak = || {
        let status = std::fs::read_to_string("/proc/self/status").unwrap_or_default();
        status.lines().find(|l| l.starts_with("VmHWM:")).map_or("unknown".into(), |l| l[6..].trim().to_string())
    };
    println!("before: peak {}", peak());
    let started = Instant::now();
    let mut files = BootFiles::open(Path::new(&var("KILN_BOOT_GAME")), &stem).unwrap();
    println!("opened {} in {:?}: peak {}", files.which(), started.elapsed(), peak());
    let answers = std::io::BufReader::new(std::fs::File::open(var("KILN_BOOT_ANSWERS")).unwrap());
    let mut wrong = Vec::new();
    // per query form: how many, the reader's own time, the slowest
    let mut forms: std::collections::BTreeMap<String, (usize, std::time::Duration, std::time::Duration)> =
        Default::default();
    let mut seen = std::collections::BTreeSet::new();
    for line in answers.lines() {
        let line: Value = serde_json::from_str(&line.unwrap()).unwrap();
        let query = line["q"].as_str().unwrap();
        let form = query.split(':').next().unwrap_or("").to_string();
        if seen.insert(form.clone()) {
            println!("at the first {form}: peak {}", peak());
        }
        let before = Instant::now();
        let _ = files.query(query);
        let took = before.elapsed();
        let entry = forms.entry(form).or_default();
        *entry = (entry.0 + 1, entry.1 + took, entry.2.max(took));
        if let Some(why) = differs(&mut files, &line) {
            wrong.push(why);
        }
    }
    for (form, (count, total, slowest)) in &forms {
        println!("{form}: {count} queries, {total:?} in the reader, slowest {slowest:?}");
    }
    println!(
        "all in {:?}; {} MiB held, {} MiB read from the resource file; peak {}",
        started.elapsed(),
        files.held_bytes() >> 20,
        files.read_bytes() >> 20,
        peak()
    );
    for why in wrong.iter().take(40) {
        println!("DIFFERS {why}");
    }
    assert!(wrong.is_empty(), "{} answers differ", wrong.len());
}
