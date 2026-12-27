//! Proof tests for play-reads-3336:
//! - Compares new `mod_package::content` / `logical_hash` directly against the old reference implementation kept here.
//! - Verifies damaged packages (wrong CRC, wrong size, bad local header, duplicate name, cut-off end) give the same
//!   error as the old implementation.
//! - Verifies a changed byte (with size and mtime restored) in the package, an unpacked file, or a cooked file is
//!   noticed at the next Play, as are missing files, writable files, symlinks, and packages replaced mid-read.
//! - Measures actual bytes read (`/proc/self/io` `rchar` on Linux) for `content` and `unpack`.
#![cfg(all(feature = "zip", feature = "cooktools"))]

use kiln_manage::cook::{self, CookReason};
use kiln_manage::game::{GameInstall, GameKind, PathMode, Platform};
use kiln_manage::{hash, mod_package, util};
use kiln_manage::{Error, ErrorCode, Result};
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::RwLock;

/// Serializes `/proc/self/io` `rchar` assertions against other tests in this binary.
static IO_GATE: RwLock<()> = RwLock::new(());

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = util::make_tree_writable(&self.0);
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn scratch(tag: &str) -> Scratch {
    let p = std::env::temp_dir().join(format!("km-play-reads-{tag}-{}", std::process::id()));
    let _ = util::make_tree_writable(&p);
    let _ = std::fs::remove_dir_all(&p);
    std::fs::create_dir_all(&p).unwrap();
    Scratch(p)
}

// ------------------------------------------------------------------- old reference implementation (base 141a3a5d01c)

#[derive(Debug, PartialEq, Eq)]
struct RefContent {
    sha256: String,
    id: String,
    name: String,
    identity: String,
    kiln: Option<String>,
    cookable: bool,
    ships_cooked: bool,
    entries: BTreeMap<String, Option<(String, u64)>>,
}

fn ref_zip_error(e: zip::result::ZipError) -> Error {
    Error::new(ErrorCode::Parse, format!(".kiln: {e}"))
}

fn ref_fold_name(rel: &str) -> String {
    use unicode_normalization::UnicodeNormalization;
    rel.nfc().collect::<String>().to_lowercase()
}

fn ref_windows_device(part: &str) -> bool {
    let stem = part.split('.').next().unwrap_or(part).to_ascii_uppercase();
    matches!(
        stem.as_str(),
        "CON" | "PRN" | "AUX" | "NUL"
            | "COM1" | "COM2" | "COM3" | "COM4" | "COM5" | "COM6" | "COM7" | "COM8" | "COM9"
            | "LPT1" | "LPT2" | "LPT3" | "LPT4" | "LPT5" | "LPT6" | "LPT7" | "LPT8" | "LPT9"
    )
}

fn ref_archive(path: &Path) -> Result<zip::ZipArchive<std::fs::File>> {
    let mut headers = std::fs::File::open(path)?;
    let mut zip = zip::ZipArchive::new(headers.try_clone()?).map_err(ref_zip_error)?;
    if zip.has_duplicate_names() || zip.has_overlapping_entries().map_err(ref_zip_error)? {
        return Err(Error::invalid("duplicate or overlapping .kiln entries"));
    }
    let mut names = BTreeMap::new();
    let mut total = 0u64;
    let zip_len = zip.len();
    for i in 0..zip_len {
        let mut entry = zip.by_index(i).map_err(ref_zip_error)?;
        let name = entry.name().map_err(ref_zip_error)?.into_owned();
        let rel = name.strip_suffix('/').unwrap_or(&name);
        kiln_manage::bundle::safe_rel_path(rel)?;
        if name.contains('\\')
            || rel.split('/').any(|p| p.is_empty() || p == "." || p == "..")
            || entry.is_symlink()
            || rel.split('/').any(ref_windows_device)
            || names.insert(ref_fold_name(rel), entry.is_dir()).is_some()
            || !matches!(entry.compression(), zip::CompressionMethod::Stored | zip::CompressionMethod::Deflated)
        {
            return Err(Error::invalid(format!("unsafe or duplicate .kiln entry: {name}")));
        }
        let declared = entry.size();
        total = total.checked_add(declared).ok_or_else(|| Error::invalid(".kiln declared size overflow"))?;
        let drained = std::io::copy(&mut entry.by_ref().take(declared.saturating_add(1)), &mut std::io::sink())?;
        if drained != declared {
            return Err(Error::invalid(format!(".kiln entry size mismatch: {name}")));
        }
        headers.seek(SeekFrom::Start(entry.central_header_start() + 38))?;
        let mut attrs = [0; 4];
        headers.read_exact(&mut attrs)?;
        if u32::from_le_bytes(attrs) & 0x400 != 0 {
            return Err(Error::invalid(format!("reparse point in .kiln entry: {name}")));
        }
        headers.seek(SeekFrom::Start(entry.header_start()))?;
        let mut local = [0; 30];
        headers.read_exact(&mut local)?;
        let word = |k| u16::from_le_bytes([local[k], local[k + 1]]);
        let dword = |k| u32::from_le_bytes(local[k..k + 4].try_into().unwrap());
        let mut raw = vec![0; word(26) as usize];
        headers.read_exact(&mut raw)?;
        let size_matches = |size: u32, expected: u64| size == u32::MAX || u64::from(size) == expected;
        if raw != entry.name_raw()
            || word(6) != entry.flags().as_u16()
            || word(6) & 0x41 != 0
            || !matches!((word(8), entry.compression()), (0, zip::CompressionMethod::Stored) | (8, zip::CompressionMethod::Deflated))
            || (word(6) & 8 == 0
                && (dword(14) != entry.crc32()
                    || !size_matches(dword(18), entry.compressed_size())
                    || !size_matches(dword(22), declared)))
        {
            return Err(Error::invalid(format!("inconsistent local .kiln entry header: {name}")));
        }
        if i + 1 == zip_len {
            headers.seek(SeekFrom::Start(entry.central_header_start() + 28))?;
            let mut lengths = [0; 6];
            headers.read_exact(&mut lengths)?;
            let variable: i64 = lengths.chunks_exact(2).map(|b| i64::from(u16::from_le_bytes([b[0], b[1]]))).sum();
            headers.seek(SeekFrom::Current(12 + variable))?;
            let mut end = [0; 4];
            headers.read_exact(&mut end)?;
            if &end != b"PK\x05\x06" && &end != b"PK\x06\x06" {
                return Err(Error::invalid(".kiln directory entry count mismatch"));
            }
        }
    }
    for (key, dir) in &names {
        if !dir {
            let prefix = format!("{key}/");
            if names.range(prefix.clone()..).next().is_some_and(|(other, _)| other.starts_with(&prefix)) {
                return Err(Error::invalid(format!(".kiln entry is both file and directory: {key}")));
            }
        }
    }
    Ok(zip)
}

fn ref_content(path: &Path) -> Result<RefContent> {
    let (sha256, _) = hash::sha256_file(path)?;
    let mut zip = ref_archive(path)?;
    let (mut entries, mut records, mut manifest) = (BTreeMap::new(), Vec::new(), None);
    for i in 0..zip.len() {
        let mut entry = zip.by_index(i).map_err(ref_zip_error)?;
        let name = entry.name().map_err(ref_zip_error)?.into_owned();
        if entry.is_dir() {
            entries.insert(name, None);
            continue;
        }
        let mut bytes = Vec::new();
        entry.read_to_end(&mut bytes)?;
        let sha = hash::hex(Sha256::digest(&bytes).as_slice());
        let size = bytes.len() as u64;
        if name == kiln_manage::manifest::KILN_MANIFEST {
            manifest = Some(bytes);
        }
        records.push(hash::Record { path: name.clone(), size, sha256: sha.clone() });
        entries.insert(name, Some((sha, size)));
    }
    let raw_manifest = manifest.ok_or_else(|| Error::invalid(".kiln has no kiln.mod.json"))?;
    let m = kiln_manage::manifest::parse_kiln(std::str::from_utf8(&raw_manifest).unwrap().trim_start_matches('\u{feff}'))?;
    let kiln = m.kiln_range().map(str::to_owned);
    let cookable = entries.iter().filter(|(_, f)| f.is_some()).any(|(n, _)| {
        n.split_once('/').is_some_and(|(top, rest)| {
            !rest.contains('/') && (rest == "cook.json" || (top == "blocks" && Path::new(rest).extension().is_some_and(|x| x == "json")))
        })
    });
    let ships_cooked = entries.keys().any(|n| hash::is_cooked_key(n.trim_end_matches('/')));
    Ok(RefContent {
        sha256,
        id: m.id,
        name: m.name,
        identity: hash::mod_identity_records(records)?,
        kiln,
        cookable,
        ships_cooked,
        entries,
    })
}

fn write_cooked_receipt(game: &Path, folder: &Path, id: &str, files: &[(&str, &[u8])]) {
    let mut map = BTreeMap::new();
    for (rel, data) in files {
        let p = folder.join("assets").join(rel);
        std::fs::create_dir_all(p.parent().unwrap()).unwrap();
        std::fs::write(&p, data).unwrap();
        map.insert((*rel).to_string(), hash::hex(Sha256::digest(data).as_slice()));
    }
    let dir = cook::receipts_dir(game);
    std::fs::create_dir_all(&dir).unwrap();
    let rec = serde_json::json!({
        "format": 1, "tool": "modelcook", "mod": folder, "recipe": "assets/cook.json", "files": map
    });
    std::fs::write(dir.join(format!("{id}.json")), rec.to_string()).unwrap();
}

fn make_game(root: &Path) -> GameInstall {
    let game = root.join("game");
    std::fs::create_dir_all(game.join("kiln/state")).unwrap();
    std::fs::write(game.join("enshrouded.exe"), b"MZ").unwrap();
    GameInstall {
        id: "g-proof".into(),
        kind: GameKind::Client,
        path: game,
        exe: "enshrouded.exe".into(),
        app_id: kiln_manage::CLIENT_APP_ID,
        library: None,
        platform: Platform::Proton,
        prefix: None,
        build_id: Some("100".into()),
        exe_sha256: None,
        steam_flavor: None,
        path_mode: PathMode::Copy,
        source: "manual".into(),
    }
}

#[cfg(target_os = "linux")]
fn proc_rchar() -> u64 {
    std::fs::read_to_string("/proc/self/io")
        .unwrap_or_default()
        .lines()
        .find_map(|l| l.strip_prefix("rchar:").and_then(|v| v.trim().parse::<u64>().ok()))
        .unwrap_or(0)
}

/// Compares `mod_package::content`, `logical_hash`, and `unpack`/`complete` against the old reference code
/// across plain, cookable, ships-cooked, and odd packages (stored, deflated, explicit dirs, NFD/NFC, empty file, dot files).
#[test]
fn new_content_and_identity_match_old_reference_on_odd_packages() {
    let _g = IO_GATE.read().unwrap();
    let s = scratch("ref-eq");
    let cases = [
        ("odd-cookable.kiln", r#"{"id":"odd","name":"Odd Mod","version":"1.0.0","apiVersion":"0.2","dependencies":{"kiln":">=0.2.0-dev.33.28"}}"#, true, false),
        ("ships-cooked.kiln", r#"{"id":"pre","name":"Pre","version":"1.0.0","apiVersion":"0.2"}"#, true, true),
        ("plain-blocks.kiln", r#"{"id":"blk","name":"Blk","version":"1.0.0","apiVersion":"0.2"}"#, false, false),
    ];
    for (fname, manifest, with_recipe, with_cooked) in cases {
        let p = s.0.join(fname);
        let mut z = zip::ZipWriter::new(std::fs::File::create(&p).unwrap());
        let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        let deflated = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
        z.add_directory("assets/", stored).unwrap();
        z.add_directory("assets/nested/", deflated).unwrap();
        z.start_file("kiln.mod.json", deflated).unwrap();
        z.write_all(manifest.as_bytes()).unwrap();
        z.start_file("assets/empty.bin", stored).unwrap();
        z.start_file("assets/cafe\u{301}.txt", deflated).unwrap();
        z.write_all(b"decomposed-utf8").unwrap();
        z.start_file("assets/.dot-entry", stored).unwrap();
        z.write_all(b"skipped-by-kdh1").unwrap();
        if with_recipe {
            z.start_file("assets/cook.json", deflated).unwrap();
            z.write_all(br#"{"format":1,"tool":"modelcook","out":"cooked","steps":[]}"#).unwrap();
        } else {
            z.start_file("blocks/items.json", deflated).unwrap();
            z.write_all(b"{}").unwrap();
        }
        if with_cooked {
            z.start_file("assets/cooked/pre.bin", stored).unwrap();
            z.write_all(b"shipped-cooked-ignored-in-identity").unwrap();
        }
        // Large enough to trigger the parallel code path (>= 512 KiB, >= 4 entries).
        for i in 0..8u8 {
            z.start_file(format!("assets/nested/chunk_{i:02}.bin"), if i % 2 == 0 { stored } else { deflated }).unwrap();
            z.write_all(&vec![i.wrapping_add(11); 100 * 1024]).unwrap();
        }
        z.finish().unwrap();

        let expected = ref_content(&p).unwrap();
        let got = mod_package::content(&p).unwrap();
        assert_eq!(got.sha256, expected.sha256, "{fname}");
        assert_eq!(got.id, expected.id, "{fname}");
        assert_eq!(got.name, expected.name, "{fname}");
        assert_eq!(got.identity, expected.identity, "{fname}");
        assert_eq!(got.kiln, expected.kiln, "{fname}");
        assert_eq!(got.cookable(), expected.cookable, "{fname}");
        assert_eq!(got.ships_cooked(), expected.ships_cooked, "{fname}");
        assert_eq!(mod_package::logical_hash(&p).unwrap(), expected.identity, "{fname}");

        let out = s.0.join(format!("unpacked-{fname}"));
        got.unpack(&p, &out).unwrap();
        assert!(got.complete(&out), "{fname}");
        assert_eq!(hash::mod_identity(&out).unwrap(), expected.identity, "{fname}");
    }
}

/// Damaged packages (wrong CRC, wrong size, bad local header, duplicate name, cut-off end) produce the exact same
/// error code and message as the old reference implementation.
#[test]
fn damaged_packages_match_old_reference_errors() {
    let _g = IO_GATE.read().unwrap();
    let s = scratch("damaged");
    let manifest = br#"{"id":"dmg","name":"Dmg","version":"1.0.0","apiVersion":"0.2"}"#;
    let payload = vec![b'Q'; 128 * 1024];
    let make_base = |name: &str| {
        let p = s.0.join(name);
        let mut z = zip::ZipWriter::new(std::fs::File::create(&p).unwrap());
        let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        z.start_file("kiln.mod.json", stored).unwrap();
        z.write_all(manifest).unwrap();
        for i in 0..6u8 {
            z.start_file(format!("f{i}.bin"), stored).unwrap();
            z.write_all(&payload).unwrap();
        }
        z.finish().unwrap();
        p
    };

    // 1. Wrong CRC
    let p_crc = make_base("bad-crc.kiln");
    let mut b = std::fs::read(&p_crc).unwrap();
    let at = b.windows(16).position(|w| w == [b'Q'; 16]).unwrap();
    b[at] ^= 0x55;
    std::fs::write(&p_crc, &b).unwrap();

    // 2. Wrong size (central + local declare smaller uncompressed size than deflate stream produces)
    let p_size = s.0.join("bad-size.kiln");
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&p_size).unwrap());
        let deflated = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
        z.start_file("kiln.mod.json", deflated).unwrap();
        z.write_all(manifest).unwrap();
        z.start_file("big.bin", deflated).unwrap();
        z.write_all(&vec![0x42u8; 4096]).unwrap();
        z.finish().unwrap();
    }
    let mut b = std::fs::read(&p_size).unwrap();
    // Patch big.bin's local and central uncompressed size (4096 -> 100) so header consistency passes and size check trips.
    let size_le = 4096u32.to_le_bytes();
    let local_big = b.windows(7).position(|w| w == b"big.bin").unwrap();
    let local_hdr = local_big - 30;
    assert_eq!(&b[local_hdr + 22..local_hdr + 26], &size_le);
    b[local_hdr + 22..local_hdr + 26].copy_from_slice(&100u32.to_le_bytes());
    let cd_big = b.windows(7).rposition(|w| w == b"big.bin").unwrap();
    let cd_hdr = cd_big - 46;
    assert_eq!(&b[cd_hdr + 24..cd_hdr + 28], &size_le);
    b[cd_hdr + 24..cd_hdr + 28].copy_from_slice(&100u32.to_le_bytes());
    std::fs::write(&p_size, &b).unwrap();

    // 3. Bad local header
    let p_hdr = make_base("bad-hdr.kiln");
    let mut b = std::fs::read(&p_hdr).unwrap();
    let pos = b.windows(6).position(|w| w == b"f2.bin").unwrap();
    b[pos..pos + 6].copy_from_slice(b"xx.bin");
    std::fs::write(&p_hdr, &b).unwrap();

    // 4. Duplicate name (case-folded)
    let p_dup = s.0.join("dup.kiln");
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&p_dup).unwrap());
        let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        z.start_file("kiln.mod.json", stored).unwrap();
        z.write_all(manifest).unwrap();
        z.start_file("Mod.dll", stored).unwrap();
        z.write_all(b"a").unwrap();
        z.start_file("mod.dll", stored).unwrap();
        z.write_all(b"b").unwrap();
        z.finish().unwrap();
    }

    // 5. Cut-off / directory entry count mismatch (EOCD declares fewer entries than central directory holds)
    let p_end = make_base("dir-count.kiln");
    let mut b = std::fs::read(&p_end).unwrap();
    let eocd = b.windows(4).rposition(|w| w == b"PK\x05\x06").unwrap();
    b[eocd + 8..eocd + 10].copy_from_slice(&2u16.to_le_bytes());
    b[eocd + 10..eocd + 12].copy_from_slice(&2u16.to_le_bytes());
    std::fs::write(&p_end, &b).unwrap();

    // 6. Truncated archive
    let p_trunc = make_base("trunc.kiln");
    let mut b = std::fs::read(&p_trunc).unwrap();
    b.truncate(b.len() - 40);
    std::fs::write(&p_trunc, &b).unwrap();

    // 7. Entries over each other: only the local header shows it (its extra field reaches into the next entry), or the
    // directory does (two entries at the same place).
    let p_extra = make_base("extra.kiln");
    let mut b = std::fs::read(&p_extra).unwrap();
    let local = b.windows(6).position(|w| w == b"f2.bin").unwrap() - 30;
    b[local + 28..local + 30].copy_from_slice(&60u16.to_le_bytes());
    std::fs::write(&p_extra, &b).unwrap();
    let p_over = make_base("over.kiln");
    let mut b = std::fs::read(&p_over).unwrap();
    let (f2, f3) = (b.windows(6).rposition(|w| w == b"f2.bin").unwrap() - 46, b.windows(6).rposition(|w| w == b"f3.bin").unwrap() - 46);
    let place: [u8; 4] = b[f2 + 42..f2 + 46].try_into().unwrap();
    b[f3 + 42..f3 + 46].copy_from_slice(&place);
    std::fs::write(&p_over, &b).unwrap();
    // 8. Both a header that is none and a wrong CRC in front of it: the header comes first
    let p_sig = make_base("no-header.kiln");
    let mut b = std::fs::read(&p_sig).unwrap();
    let at = b.windows(16).position(|w| w == [b'Q'; 16]).unwrap();
    b[at] ^= 0x55;
    let local = b.windows(6).position(|w| w == b"f4.bin").unwrap() - 30;
    b[local] = 0;
    std::fs::write(&p_sig, &b).unwrap();

    for (label, path) in [
        ("extra field into the next entry", &p_extra),
        ("two entries at one place", &p_over),
        ("no local header", &p_sig),
        ("wrong CRC", &p_crc),
        ("wrong size", &p_size),
        ("bad local header", &p_hdr),
        ("duplicate name", &p_dup),
        ("directory entry count mismatch", &p_end),
        ("truncated end", &p_trunc),
    ] {
        let old = ref_content(path).unwrap_err();
        let new = mod_package::content(path).unwrap_err();
        assert_eq!((new.code, new.message.as_str()), (old.code, old.message.as_str()), "{label}");
    }
}

/// Changed bytes (even when size and mtime are put back afterwards) in the package, an unpacked file, or a cooked file
/// are noticed at the next Play, along with missing files, writable files, and symlinks.
#[test]
fn play_notices_changed_bytes_missing_writable_and_links() {
    let _g = IO_GATE.read().unwrap();
    let s = scratch("tamper");
    let inst = make_game(&s.0);
    let pkg = inst.path.join("kiln/profiles/p/kiln/tamper.kiln");
    std::fs::create_dir_all(pkg.parent().unwrap()).unwrap();
    let manifest = br#"{"id":"tamper","name":"Tamper","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}"#;
    let write_pkg = |byte: u8| {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&pkg).unwrap());
        let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        z.start_file("kiln.mod.json", stored).unwrap();
        z.write_all(manifest).unwrap();
        z.start_file("assets/cook.json", stored).unwrap();
        z.write_all(br#"{"format":1,"tool":"modelcook","out":"cooked","steps":[]}"#).unwrap();
        for i in 0..10u8 {
            z.start_file(format!("assets/p{i:02}.bin"), stored).unwrap();
            z.write_all(&vec![byte.wrapping_add(i); 80 * 1024]).unwrap();
        }
        z.finish().unwrap();
    };
    write_pkg(1);
    std::fs::write(
        inst.path.join("kiln/profile.json"),
        serde_json::json!({
            "format": 1, "id": "p", "generation": 1,
            "mods": { "kiln": [{ "id": "tamper", "path": "profiles/p/kiln/tamper.kiln", "enabled": true }] }
        }).to_string(),
    ).unwrap();

    // Unpack + write 10 cooked files + receipt + cooked.json so Play starts unchanged.
    let c = mod_package::content(&pkg).unwrap();
    let folder = c.folder(&inst.path.join("kiln/data"));
    c.unpack(&pkg, &folder).unwrap();
    let cooked_blobs: Vec<(String, Vec<u8>)> = (0..10u8).map(|i| (format!("cooked/c{i:02}.bin"), vec![0x20 + i; 80 * 1024])).collect();
    let refs: Vec<(&str, &[u8])> = cooked_blobs.iter().map(|(k, v)| (k.as_str(), v.as_slice())).collect();
    write_cooked_receipt(&inst.path, &folder, "tamper", &refs);
    std::fs::write(
        inst.path.join("kiln/state/cooked.json"),
        serde_json::json!({
            "format": 1,
            "mods": { "tamper": { "identity": c.identity, "gameBuild": "steam:100", "at": "2026-12-25T00:00:00Z", "ok": true, "files": true, "kiln": kiln_manage::version() } }
        }).to_string(),
    ).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, None, "clean baseline");

    // 1. Changed byte in a cooked file with same size and restored mtime -> FilesGone
    let cf = folder.join("assets/cooked/c05.bin");
    let orig_cooked = std::fs::read(&cf).unwrap();
    let orig_cooked_mtime = std::fs::metadata(&cf).unwrap().modified().unwrap();
    let mut mod_cooked = orig_cooked.clone();
    mod_cooked[1234] ^= 1;
    std::fs::write(&cf, &mod_cooked).unwrap();
    std::fs::OpenOptions::new().write(true).open(&cf).unwrap().set_modified(orig_cooked_mtime).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::FilesGone));
    std::fs::write(&cf, &orig_cooked).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, None);

    // 2. Missing cooked file -> FilesGone
    std::fs::remove_file(&cf).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::FilesGone));
    // Symlink in cooked folder -> FilesGone
    #[cfg(unix)]
    {
        let out_file = s.0.join("cooked-outside.bin");
        std::fs::write(&out_file, &orig_cooked).unwrap();
        std::os::unix::fs::symlink(&out_file, &cf).unwrap();
        assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::FilesGone));
        std::fs::remove_file(&cf).unwrap();
    }
    std::fs::write(&cf, &orig_cooked).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, None);

    // 3. Writable unpacked file -> FilesGone
    let uf = folder.join("assets/p05.bin");
    let orig_unpacked = std::fs::read(&uf).unwrap();
    let orig_unpacked_mtime = std::fs::metadata(&uf).unwrap().modified().unwrap();
    util::make_writable(&uf).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::FilesGone));

    // 4. Changed byte in unpacked file (same size, mtime restored, read-only restored) -> FilesGone
    let mut mod_unpacked = orig_unpacked.clone();
    mod_unpacked[5555] ^= 1;
    std::fs::write(&uf, &mod_unpacked).unwrap();
    std::fs::OpenOptions::new().write(true).open(&uf).unwrap().set_modified(orig_unpacked_mtime).unwrap();
    let mut perms = std::fs::metadata(&uf).unwrap().permissions();
    perms.set_readonly(true);
    std::fs::set_permissions(&uf, perms).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::FilesGone));

    // 5. Missing unpacked file and symlink in unpacked folder -> FilesGone
    util::make_writable(&uf).unwrap();
    std::fs::remove_file(&uf).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::FilesGone));
    #[cfg(unix)]
    {
        let out_file = s.0.join("unpacked-outside.bin");
        std::fs::write(&out_file, &orig_unpacked).unwrap();
        std::os::unix::fs::symlink(&out_file, &uf).unwrap();
        assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::FilesGone));
        std::fs::remove_file(&uf).unwrap();
    }
    std::fs::write(&uf, &orig_unpacked).unwrap();
    let mut perms = std::fs::metadata(&uf).unwrap().permissions();
    perms.set_readonly(true);
    std::fs::set_permissions(&uf, perms).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, None);

    // 6. Changed byte in the .kiln package (same size, mtime restored) -> ModChanged
    let orig_pkg_len = std::fs::metadata(&pkg).unwrap().len();
    let orig_pkg_mtime = std::fs::metadata(&pkg).unwrap().modified().unwrap();
    write_pkg(2);
    assert_eq!(std::fs::metadata(&pkg).unwrap().len(), orig_pkg_len, "same packed size");
    std::fs::OpenOptions::new().write(true).open(&pkg).unwrap().set_modified(orig_pkg_mtime).unwrap();
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, Some(CookReason::ModChanged));
}

/// Package replaced between `content` and `unpack` is refused with `HashMismatch`.
#[test]
fn package_replaced_before_unpack_is_refused() {
    let _g = IO_GATE.read().unwrap();
    let s = scratch("replaced");
    let pkg = s.0.join("rep.kiln");
    let manifest = br#"{"id":"rep","name":"Rep","version":"1.0.0","apiVersion":"0.2"}"#;
    let write_pkg = |v: u8, count: u8| {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&pkg).unwrap());
        let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        z.start_file("kiln.mod.json", stored).unwrap();
        z.write_all(manifest).unwrap();
        for i in 0..count {
            z.start_file(format!("d{i}.bin"), stored).unwrap();
            z.write_all(&vec![v.wrapping_add(i); 100 * 1024]).unwrap();
        }
        z.finish().unwrap();
    };
    write_pkg(1, 8);
    let c = mod_package::content(&pkg).unwrap();
    // Same entry count, different bytes:
    write_pkg(9, 8);
    let err = c.unpack(&pkg, &s.0.join("out1")).unwrap_err();
    assert_eq!(err.code, ErrorCode::HashMismatch);
    // Fewer entries than planned:
    write_pkg(1, 6);
    let err2 = c.unpack(&pkg, &s.0.join("out2")).unwrap_err();
    assert_eq!(err2.code, ErrorCode::HashMismatch);
}

/// Point 1 bytes-read check (RED on base 141a3a5d01c where `content` read ~3x and `unpack` read ~2x):
/// `content` now reads <= 2.2x (1x whole-file SHA-256 + 1x single entry pass) and `unpack` reads <= 1.2x (headers + 1x write+hash).
#[cfg(target_os = "linux")]
#[test]
fn point1_content_and_unpack_read_entries_only_once() {
    let _g = IO_GATE.write().unwrap();
    let s = scratch("rchar-p1");
    let pkg = s.0.join("sized.kiln");
    let manifest = br#"{"id":"sized","name":"Sized","version":"1.0.0","apiVersion":"0.2"}"#;
    {
        let mut z = zip::ZipWriter::new(std::fs::File::create(&pkg).unwrap());
        let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
        z.start_file("kiln.mod.json", stored).unwrap();
        z.write_all(manifest).unwrap();
        for i in 0..16u8 {
            z.start_file(format!("blob_{i:02}.bin"), stored).unwrap();
            z.write_all(&vec![i; 512 * 1024]).unwrap();
        }
        z.finish().unwrap();
    }
    let pkg_size = std::fs::metadata(&pkg).unwrap().len(); // ~8 MiB

    let r0 = proc_rchar();
    let c = mod_package::content(&pkg).unwrap();
    let content_read = proc_rchar().saturating_sub(r0);
    // Base reads ~3.0x (1x sha256_file + 1x archive drain + 1x entry hash); Point 1 reads ~2.0x.
    assert!(
        content_read < (pkg_size * 23) / 10,
        "content() read {content_read} bytes for {pkg_size}-byte package ({:.2}x, expected < 2.3x)",
        content_read as f64 / pkg_size as f64
    );

    let r1 = proc_rchar();
    c.unpack(&pkg, &s.0.join("unpacked")).unwrap();
    let unpack_read = proc_rchar().saturating_sub(r1);
    // Base reads ~2.0x (1x archive drain + 1x unpack); Point 1 reads ~1.0x.
    assert!(
        unpack_read < (pkg_size * 13) / 10,
        "unpack() read {unpack_read} bytes for {pkg_size}-byte package ({:.2}x, expected < 1.3x)",
        unpack_read as f64 / pkg_size as f64
    );
}

fn write_cookable_pkg(path: &Path, id: &str, byte: u8, count: u8, chunk_bytes: usize) {
    let manifest = format!(r#"{{"id":"{id}","name":"{id}","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}}"#);
    let mut z = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
    let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    z.start_file("kiln.mod.json", stored).unwrap();
    z.write_all(manifest.as_bytes()).unwrap();
    z.start_file("assets/cook.json", stored).unwrap();
    z.write_all(br#"{"format":1,"tool":"modelcook","out":"cooked","steps":[]}"#).unwrap();
    for i in 0..count {
        z.start_file(format!("assets/p{i:02}.bin"), stored).unwrap();
        z.write_all(&vec![byte.wrapping_add(i); chunk_bytes]).unwrap();
    }
    z.finish().unwrap();
}

fn setup_profile(inst: &GameInstall, id: &str, rel_pkg: &str) {
    std::fs::write(
        inst.path.join("kiln/profile.json"),
        serde_json::json!({
            "format": 1, "id": "p", "generation": 1,
            "mods": { "kiln": [{ "id": id, "path": rel_pkg, "enabled": true }] }
        }).to_string(),
    ).unwrap();
}

/// Point 2 bytes-read check (RED on Commit 1 where first cook read package 3x + folder 2x + cooked 1x ~= 9x pkg):
/// With Point 2, plan + first cook reads package once (2x) + unpack (1x) + holds (1x) and 0 cooked bytes (< 5x pkg).
#[cfg(target_os = "linux")]
#[test]
fn point2_first_cook_reads_package_and_folder_once_and_skips_cooked_hash() {
    let _g = IO_GATE.write().unwrap();
    let s = scratch("rchar-p2");
    let inst = make_game(&s.0);
    let pkg = inst.path.join("kiln/profiles/p/kiln/p2.kiln");
    std::fs::create_dir_all(pkg.parent().unwrap()).unwrap();
    write_cookable_pkg(&pkg, "p2", 1, 12, 512 * 1024); // ~6 MiB stored
    setup_profile(&inst, "p2", "profiles/p/kiln/p2.kiln");
    let pkg_size = std::fs::metadata(&pkg).unwrap().len();
    let cooked_blobs: Vec<(String, Vec<u8>)> = (0..12u8).map(|i| (format!("cooked/c{i:02}.bin"), vec![0x40 + i; 512 * 1024])).collect();

    let r0 = proc_rchar();
    let jobs = cook::plan(&inst).unwrap();
    assert_eq!(jobs.len(), 1);
    assert_eq!(jobs[0].reason, Some(CookReason::NotCooked));
    let run = cook::cook_mods(
        &inst,
        &jobs,
        Ok(()),
        &mut |job, _| {
            let refs: Vec<(&str, &[u8])> = cooked_blobs.iter().map(|(k, v)| (k.as_str(), v.as_slice())).collect();
            write_cooked_receipt(&inst.path, &job.folder, &job.id, &refs);
            (true, String::new())
        },
        &mut |_, _, _, _| {},
        &|| false,
    ).unwrap();
    let total_read = proc_rchar().saturating_sub(r0);
    assert!(run.mods[0].ok, "cook failed: {:?}", run.mods[0].error);
    assert!(
        total_read < pkg_size * 5,
        "plan + first cook read {total_read} bytes for {pkg_size}-byte pkg + equal cooked ({:.2}x pkg, expected < 5.0x)",
        total_read as f64 / pkg_size as f64
    );
    let state: serde_json::Value = serde_json::from_slice(&std::fs::read(inst.path.join("kiln/state/cooked.json")).unwrap()).unwrap();
    assert_eq!(state["mods"]["p2"]["files"], true);
    assert_eq!(state["mods"]["p2"]["identity"], jobs[0].identity);
    assert_eq!(cook::plan(&inst).unwrap()[0].reason, None);
}

/// Replacing the `.kiln` between `plan` and `cook_mods` (even with the same size and restored write time)
/// must not reuse the stale planned `Content`; replacing it during the cook must also be noticed.
#[test]
fn point2_package_replaced_between_plan_and_cook_is_noticed() {
    let _g = IO_GATE.read().unwrap();
    let s = scratch("p2-replace");
    let inst = make_game(&s.0);
    let pkg = inst.path.join("kiln/profiles/p/kiln/rep2.kiln");
    std::fs::create_dir_all(pkg.parent().unwrap()).unwrap();
    write_cookable_pkg(&pkg, "rep2", 1, 8, 80 * 1024);
    setup_profile(&inst, "rep2", "profiles/p/kiln/rep2.kiln");

    // Pre-unpack v1 so a stale handoff would wrongly think the folder already holds the package.
    let c1 = mod_package::content(&pkg).unwrap();
    let folder1 = c1.folder(&inst.path.join("kiln/data"));
    c1.unpack(&pkg, &folder1).unwrap();
    let mut jobs = cook::plan(&inst).unwrap();
    jobs[0] = cook::asked(jobs[0].clone());

    // Replace pkg with v2 of identical size and restored mtime between plan and cook_mods.
    let orig_len = std::fs::metadata(&pkg).unwrap().len();
    let orig_mtime = std::fs::metadata(&pkg).unwrap().modified().unwrap();
    write_cookable_pkg(&pkg, "rep2", 9, 8, 80 * 1024);
    assert_eq!(std::fs::metadata(&pkg).unwrap().len(), orig_len);
    std::fs::OpenOptions::new().write(true).open(&pkg).unwrap().set_modified(orig_mtime).unwrap();
    let expected_v2_id = mod_package::logical_hash(&pkg).unwrap();
    assert_ne!(expected_v2_id, c1.identity);

    let mut seen_byte = 0u8;
    let run = cook::cook_mods(
        &inst,
        &jobs,
        Ok(()),
        &mut |job, _| {
            seen_byte = std::fs::read(job.folder.join("assets/p00.bin")).unwrap()[0];
            write_cooked_receipt(&inst.path, &job.folder, &job.id, &[("cooked/out.bin", b"ok")]);
            (true, String::new())
        },
        &mut |_, _, _, _| {},
        &|| false,
    ).unwrap();
    assert!(run.mods[0].ok, "{:?}", run.mods[0].error);
    assert_eq!(seen_byte, 9, "cook must see v2 bytes, not stale v1 handoff");
    let state: serde_json::Value = serde_json::from_slice(&std::fs::read(inst.path.join("kiln/state/cooked.json")).unwrap()).unwrap();
    assert_eq!(state["mods"]["rep2"]["identity"], expected_v2_id);
}

/// A cook that alters one of the package's own files is caught by `package_changed`, restored, and recorded failed.
#[test]
fn point2_cook_modifying_package_file_is_caught_and_restored() {
    let _g = IO_GATE.read().unwrap();
    let s = scratch("p2-mutated");
    let inst = make_game(&s.0);
    let pkg = inst.path.join("kiln/profiles/p/kiln/mut.kiln");
    std::fs::create_dir_all(pkg.parent().unwrap()).unwrap();
    write_cookable_pkg(&pkg, "mut", 3, 8, 80 * 1024);
    setup_profile(&inst, "mut", "profiles/p/kiln/mut.kiln");

    let jobs = cook::plan(&inst).unwrap();
    let orig_id = jobs[0].identity.clone();
    let run = cook::cook_mods(
        &inst,
        &jobs,
        Ok(()),
        &mut |job, _| {
            let f = job.folder.join("assets/cook.json");
            util::make_writable(&f).unwrap();
            std::fs::write(&f, b"{\"tampered\":true}").unwrap();
            (true, String::new())
        },
        &mut |_, _, _, _| {},
        &|| false,
    ).unwrap();
    assert!(!run.mods[0].ok);
    assert!(run.mods[0].error.as_deref().unwrap_or("").contains("the cook changed files of the package"));
    assert_eq!(hash::mod_identity(&jobs[0].folder).unwrap(), orig_id);
    assert!(std::fs::metadata(jobs[0].folder.join("assets/cook.json")).unwrap().permissions().readonly());
}
