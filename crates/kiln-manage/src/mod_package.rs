//! Read-only .kiln mods, distinct from Crucible's .kilnpack modpacks. Library metadata lives beside the original
//! package, never inside it. Only the manifest and display icons are mirrored; code and baked content stay zipped.
use crate::{Error, ErrorCode, Result};
use std::path::Path;
#[cfg(feature = "zip")]
use std::sync::atomic::AtomicU64;

#[path = "fast_read.rs"]
pub(crate) mod fast_read;

pub const EXTENSION: &str = "kiln";
pub const MIME: &str = "application/vnd.kiln.mod+zip";
/// A profile path, direct deployment and a server copy all name the single package, never its metadata folder.
pub(crate) fn filename(id: &str) -> String { format!("{id}.kiln") }

#[doc(hidden)]
pub fn payload(rec: &crate::library::ImportRecord) -> Option<&str> {
    rec.file.as_deref().filter(|name| rec.kind == crate::manifest::ModKind::Kiln && *name == filename(&rec.id))
}

/// Check declared sizes from the central directory alone. No inflater or whole-file pass can start
/// until every declaration fits, even if another header will later fail verification.
#[cfg(feature = "zip")]
fn declared_bytes<R: std::io::Read + std::io::Seek>(zip: &zip::ZipArchive<R>, packed: u64, stop: &dyn Fn() -> bool) -> Result<u64> {
    let limit = crate::mod_size::expanded(packed);
    let mut total = 0u64;
    for i in 0..zip.len() {
        if stop() { return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln.")); }
        let e = zip.by_index_data(i).map_err(zip_error)?;
        if e.encrypted() { return Err(crate::quick::zip_password()); }
        if e.is_dir() && e.size() != 0 { return Err(Error::invalid("A .kiln directory cannot contain data.")); }
        if e.unix_mode().is_some_and(|mode| !matches!(mode & 0o170000, 0 | 0o040000 | 0o100000)) {
            return Err(Error::invalid("Links and special files are not allowed in a .kiln."));
        }
        crate::mod_size::file_size(e.size())?;
        total = total.checked_add(e.size()).ok_or_else(|| Error::invalid(".kiln declared size overflow"))?;
        if total > limit { return Err(crate::mod_size::too_large(limit)); }
        if e.size() > 4 << 20 && e.name().is_ok_and(|name| name == crate::manifest::KILN_MANIFEST) {
            return Err(Error::invalid("The mod manifest is larger than 4 MiB."));
        }
    }
    Ok(total)
}

/// Unpacking and an optional cook also need space when the game can read a package in place.
#[cfg(feature = "zip")]
pub(crate) fn game_space(path: &Path, copy: u64, progress: &mut dyn crate::task::Progress) -> Result<(u64, u64)> {
    let file = std::fs::File::open(path)?;
    let packed = file.metadata()?.len();
    crate::mod_size::file_size(packed)?;
    let zip = zip::ZipArchive::new(file).map_err(zip_error)?;
    let unpacked = declared_bytes(&zip, packed, &|| progress.canceled())?;
    let (mut recipe, mut baked) = (false, false);
    for i in 0..zip.len() {
        if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln.")); }
        let e = zip.by_index_data(i).map_err(zip_error)?;
        let name = e.name().map_err(zip_error)?;
        recipe |= !e.is_dir() && cook_input(&name);
        baked |= crate::hash::is_cooked_key(name.trim_end_matches('/'));
    }
    Ok((crate::mod_size::footprint(copy, unpacked, recipe && !baked), u64::from(copy != 0) + zip.len() as u64))
}

/// Verify the exact bytes against the immutable Library identity before publishing by same-filesystem rename.
pub(crate) fn place(src: &Path, rec: &crate::library::ImportRecord, dst: &Path) -> Result<(String, bool)> {
    place_with(src, rec, dst, &mut crate::task::NoProgress)
}

pub(crate) fn place_with(src: &Path, rec: &crate::library::ImportRecord, dst: &Path, progress: &mut dyn crate::task::Progress)
    -> Result<(String, bool)> {
    let name = payload(rec).ok_or_else(|| Error::invalid("not a packaged Library mod"))?;
    let records = crate::hash::records_with(src, false, progress)?;
    let hash = records.iter().find(|r| r.path == name).map(|r| r.sha256.clone());
    let hash = hash.filter(|_| crate::hash::mod_identity_records(records).is_ok_and(|h| h == rec.hash))
        .ok_or_else(|| Error::new(ErrorCode::HashMismatch, format!("{}: package changed in the Library", rec.id)))?;
    if dst.is_file() && crate::hash::sha256_file_with(dst, progress)?.0 == hash { return Ok((hash, false)); }
    let size = std::fs::metadata(src.join(name))?.len();
    crate::mod_size::file_size(size)?;
    let tmp = crate::library::TempDir::scratch_checked(dst.parent().unwrap(), "kiln-place", || {
        #[cfg(feature = "zip")]
        let (bytes, files) = game_space(&src.join(name), size, progress)?;
        #[cfg(not(feature = "zip"))]
        let (bytes, files) = (size, 1);
        crate::mod_size::room(dst, bytes, 0, false, files)
    })?;
    let staged = tmp.path().join("payload");
    let mut file = std::fs::File::create_new(&staged)?;
    crate::task::stream(std::fs::File::open(src.join(name))?, &mut file, size, progress, "Copying to the game")?;
    file.sync_all()?;
    drop(file);
    if crate::hash::sha256_file_with(&staged, progress)?.0 != hash { return Err(Error::new(ErrorCode::HashMismatch, "package changed while copying")); }
    crate::util::rename_replace(&staged, dst)?;
    Ok((hash, true))
}

pub fn is_package(path: &Path) -> bool {
    path.extension().is_some_and(|e| e.eq_ignore_ascii_case(EXTENSION))
}

#[cfg(feature = "zip")]
fn archive(path: &Path) -> Result<zip::ZipArchive<fast_read::AtReader>> {
    archive_until(path, &|| false)
}

/// [`archive`], asking `stop` before each entry and while it inflates; a true answer ends it with
/// `ErrorCode::Canceled`. The checks are the same.
#[cfg(feature = "zip")]
fn archive_until(path: &Path, stop: &dyn Fn() -> bool) -> Result<zip::ZipArchive<fast_read::AtReader>> {
    archive_checked(path, stop, true)
}

/// [`archive_until`]; without `inflate` every check but the ones that need an entry's bytes (its real size and CRC):
/// only for a caller that makes those for each entry it reads ([`Reader::read`], [`Content::unpack`]).
#[cfg(feature = "zip")]
fn archive_checked(path: &Path, stop: &dyn Fn() -> bool, inflate: bool) -> Result<zip::ZipArchive<fast_read::AtReader>> {
    let mode = if inflate { InspectMode::VerifyOnly { capture_manifest: false } } else { InspectMode::HeadersOnly };
    Ok(inspect_archive(path, mode, fast_read::play_workers(), stop, None)?.zip)
}

#[cfg(feature = "zip")]
enum InspectMode<'a> {
    HeadersOnly,
    VerifyOnly { capture_manifest: bool },
    HashEntries { capture_manifest: bool, hash_whole_file: bool },
    #[cfg_attr(not(feature = "cooktools"), allow(dead_code))]
    Stage(&'a Path),
}

#[cfg(feature = "zip")]
struct EntryMeta {
    name: String,
    is_dir: bool,
    declared: u64,
    compressed_size: u64,
    crc32: u32,
    flags: u16,
    compression: zip::CompressionMethod,
    header_start: u64,
    central_header_start: u64,
}

#[cfg(feature = "zip")]
struct InspectedArchive {
    zip: zip::ZipArchive<fast_read::AtReader>,
    whole_sha256: Option<String>,
    entries: Vec<(String, Option<(String, u64)>)>,
    manifest: Option<Vec<u8>>,
    #[cfg(feature = "cooktools")]
    stamp: Option<(fast_read::FileIdentity, String)>,
}

/// Streams an entry through EOF (which checks its CRC) up to `declared + 1` bytes, asking `stop` every 4 MiB,
/// optionally computing its SHA-256 and capturing its bytes (for `kiln.mod.json`).
#[cfg(feature = "zip")]
fn stream_entry_until(
    entry: &mut impl std::io::Read,
    declared: u64,
    buf: &mut [u8],
    hash: bool,
    mut capture: Option<&mut Vec<u8>>,
    mut output: Option<&mut std::fs::File>,
    bytes: Option<&AtomicU64>,
    stop: &dyn Fn() -> bool,
) -> Result<(u64, Option<String>)> {
    use sha2::{Digest, Sha256};
    use std::io::Read;
    let mut digest = hash.then(Sha256::new);
    let (mut total, mut since) = (0u64, 0u64);
    let mut reader = entry.take(declared.saturating_add(1));
    loop {
        let n = match reader.read(buf) {
            Ok(0) => return Ok((total, digest.map(|d| crate::hash::hex(&d.finalize())))),
            Ok(n) => n,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(e.into()),
        };
        if let Some(d) = &mut digest {
            d.update(&buf[..n]);
        }
        if let Some(out) = capture.as_deref_mut() {
            out.extend_from_slice(&buf[..n]);
        }
        if let Some(file) = output.as_deref_mut() {
            std::io::Write::write_all(file, &buf[..n])?;
        }
        total += n as u64;
        if let Some(bytes) = bytes { bytes.fetch_add(n as u64, std::sync::atomic::Ordering::Relaxed); }
        since += n as u64;
        if bytes.is_some() || since >= fast_read::STOP_EVERY_BYTES {
            since = 0;
            if stop() {
                return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln."));
            }
        }
    }
}

/// Checks one entry's `by_index`, optional inflate/CRC/size/SHA-256, central reparse attribute, local header
/// consistency, and (for the last entry) central-directory end marker. Matches the exact check order of `archive_checked`.
#[cfg(feature = "zip")]
fn check_one_entry(
    zip: &mut zip::ZipArchive<fast_read::AtReader>,
    headers: &mut fast_read::AtReader,
    i: usize,
    zip_len: usize,
    meta: &EntryMeta,
    inflate: bool,
    hash_entry: bool,
    capture_manifest: bool,
    stage: Option<&Path>,
    bytes: Option<&AtomicU64>,
    buf: &mut [u8],
    stop: &dyn Fn() -> bool,
) -> Result<(Option<(String, u64)>, Option<Vec<u8>>)> {
    let mut entry = zip.by_index(i).map_err(zip_error)?; // encrypted / unsupported entries refuse here
    let mut manifest_bytes = None;
    let mut sha_size = None;
    if inflate {
        #[cfg(test)]
        if !meta.is_dir { fast_read::counters::inc_zip_entry_inflated(); }
        let want_manifest = capture_manifest && !meta.is_dir && meta.name == crate::manifest::KILN_MANIFEST;
        let mut cap = want_manifest.then(|| Vec::with_capacity(meta.declared.min(64 * 1024) as usize));
        let mut output = None;
        if let Some(root) = stage {
            let path = root.join(meta.name.trim_end_matches('/'));
            if meta.is_dir {
                std::fs::create_dir_all(path)?;
            } else {
                std::fs::create_dir_all(path.parent().unwrap_or(root))?;
                output = Some(std::fs::File::create_new(path)?);
            }
        }
        let (read_len, sha) = stream_entry_until(&mut entry, meta.declared, buf, hash_entry && !meta.is_dir, cap.as_mut(), output.as_mut(), bytes, stop)?;
        if read_len != meta.declared {
            return Err(Error::invalid(format!(".kiln entry size mismatch: {}", meta.name)));
        }
        if let Some(file) = output {
            let mut perms = file.metadata()?.permissions();
            perms.set_readonly(true);
            file.set_permissions(perms)?;
        }
        if hash_entry && !meta.is_dir { sha_size = Some((sha.expect("hashed"), read_len)); }
        manifest_bytes = cap;
    }
    let expected_name_raw = entry.name_raw().to_vec();
    drop(entry);

    let mut attrs = [0; 4];
    headers.read_exact_at(meta.central_header_start + 38, &mut attrs)?;
    if u32::from_le_bytes(attrs) & 0x400 != 0 {
        return Err(Error::invalid(format!("reparse point in .kiln entry: {}", meta.name)));
    }
    let mut local = [0; 30];
    headers.read_exact_at(meta.header_start, &mut local)?;
    let word = |k| u16::from_le_bytes([local[k], local[k + 1]]);
    let dword = |k| u32::from_le_bytes(local[k..k + 4].try_into().unwrap());
    let mut raw = vec![0; word(26) as usize];
    headers.read_exact_at(meta.header_start + 30, &mut raw)?;
    let size_matches = |size: u32, expected: u64| size == u32::MAX || u64::from(size) == expected;
    if raw != expected_name_raw || word(6) != meta.flags || word(6) & 0x41 != 0
        || !matches!((word(8), meta.compression), (0, zip::CompressionMethod::Stored) | (8, zip::CompressionMethod::Deflated))
        || (word(6) & 8 == 0 && (dword(14) != meta.crc32
            || !size_matches(dword(18), meta.compressed_size) || !size_matches(dword(22), meta.declared)))
    {
        return Err(Error::invalid(format!("inconsistent local .kiln entry header: {}", meta.name)));
    }
    if i + 1 == zip_len {
        let mut lengths = [0; 6];
        headers.read_exact_at(meta.central_header_start + 28, &mut lengths)?;
        let variable: u64 = lengths.chunks_exact(2).map(|b| u64::from(u16::from_le_bytes([b[0], b[1]]))).sum();
        let mut end = [0; 4];
        headers.read_exact_at(meta.central_header_start + 28 + 6 + 12 + variable, &mut end)?;
        if &end != b"PK\x05\x06" && &end != b"PK\x06\x06" {
            return Err(Error::invalid(".kiln directory entry count mismatch"));
        }
    }
    Ok((sha_size, manifest_bytes))
}

/// Whether the directory alone already shows entries that lie over each other or over the directory, as a small package that
/// unpacks to a huge one does. A local header can only add an extra field (at most 64 KiB) to what is counted here.
#[cfg(feature = "zip")]
fn directory_overlaps(zip: &zip::ZipArchive<fast_read::AtReader>) -> bool {
    let mut ranges = Vec::with_capacity(zip.len());
    for i in 0..zip.len() {
        let Ok(e) = zip.by_index_data(i) else { return true };
        let Some(end) = e.header_start().checked_add(30 + e.name_raw().len() as u64).and_then(|at| at.checked_add(e.compressed_size())) else { return true };
        ranges.push((e.header_start(), end));
    }
    ranges.sort_unstable();
    ranges.iter().any(|r| r.1 > zip.central_directory_start()) || ranges.windows(2).any(|w| w[0].1 > w[1].0)
}

#[cfg(feature = "zip")]
fn inspect_progress(path: &Path, mode: InspectMode<'_>, stop: &dyn Fn() -> bool, progress: &mut dyn crate::task::Progress)
    -> Result<InspectedArchive> {
    let bytes = AtomicU64::new(0);
    let canceled = fast_read::reporting(&bytes, progress, "Checking mod");
    inspect_archive(path, mode, fast_read::play_workers(), &|| stop() || canceled(), Some(&bytes))
}

/// Validates (and optionally hashes) every entry of a `.kiln` package in one pass via `fast_read::run_indexed_with`.
/// Returns entries in package order and preserves the exact first-in-order error of serial `archive_checked`.
#[cfg(feature = "zip")]
fn inspect_archive(path: &Path, mode: InspectMode<'_>, workers: usize, stop: &dyn Fn() -> bool,
    bytes: Option<&AtomicU64>) -> Result<InspectedArchive> {
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::{Arc, Mutex};

    if stop() {
        return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln."));
    }
    let stage = if let InspectMode::Stage(root) = mode { Some(root) } else { None };
    let (inflate, hash_entries, capture_manifest, hash_whole_file) = match mode {
        InspectMode::HeadersOnly => (false, false, false, false),
        InspectMode::VerifyOnly { capture_manifest } => (true, false, capture_manifest, false),
        InspectMode::HashEntries { capture_manifest, hash_whole_file } => (true, true, capture_manifest, hash_whole_file),
        InspectMode::Stage(_) => (true, true, true, true),
    };
    let workers = workers.max(1);
    let io = Arc::new(fast_read::IoLimiter::new(fast_read::io_concurrency(workers)));
    let reader = fast_read::AtReader::open(path, io)?;
    crate::mod_size::file_size(reader.len())?;
    let mut zip = zip::ZipArchive::new(reader.clone()).map_err(zip_error)?;
    let expanded = declared_bytes(&zip, reader.len(), stop)?;
    // The exact answer needs every entry's local header, which is one place in the file per entry: a hard disk would go
    // through the whole package once for that alone. What the directory alone shows is refused here, before anything is
    // unpacked; the rest is asked below, when all headers were read.
    let overlap_later = inflate && stage.is_none() && !directory_overlaps(&zip);
    let overlaps = |zip: &mut zip::ZipArchive<fast_read::AtReader>| match zip.has_overlapping_entries().map_err(zip_error) {
        Ok(false) => Ok(()),
        Ok(true) => Err(Error::invalid("duplicate or overlapping .kiln entries")),
        Err(e) => Err(e),
    };
    if zip.has_duplicate_names() {
        return Err(Error::invalid("duplicate or overlapping .kiln entries"));
    }
    if !overlap_later { overlaps(&mut zip)?; }

    // Phase 1: central directory metadata checks in package order (no entry payload I/O).
    // On error at `k`, still check `0..=k` in Phase 2 so earlier entry errors (or `by_index(k)`) win in order.
    let zip_len = zip.len();
    let mut names = std::collections::BTreeMap::new();
    let mut first_meta_err: Option<(usize, Error)> = None;
    let mut metas = Vec::with_capacity(zip_len);
    for i in 0..zip_len {
        if stop() {
            return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln."));
        }
        let entry = zip.by_index_data(i).map_err(zip_error)?;
        let name = match entry.name().map_err(zip_error) {
            Ok(n) => n.into_owned(),
            Err(e) => { first_meta_err = Some((i, e)); break; }
        };
        let rel = name.strip_suffix('/').unwrap_or(&name);
        if let Err(e) = crate::bundle::safe_rel_path(rel) {
            first_meta_err = Some((i, e));
            break;
        }
        if name.contains('\\') || rel.split('/').any(|p| p.is_empty() || p == "." || p == "..")
            || entry.is_symlink() || rel.split('/').any(crate::modpack::pack::windows_device)
            || names.insert(crate::modpack::pack::fold_name(rel), entry.is_dir()).is_some()
            || !matches!(entry.compression(), zip::CompressionMethod::Stored | zip::CompressionMethod::Deflated)
        {
            first_meta_err = Some((i, Error::invalid(format!("unsafe or duplicate .kiln entry: {name}"))));
            break;
        }
        let declared = entry.size();
        metas.push(EntryMeta {
            name, is_dir: entry.is_dir(), declared, compressed_size: entry.compressed_size(),
            crc32: entry.crc32(), flags: entry.flags().as_u16(), compression: entry.compression(),
            header_start: entry.header_start(), central_header_start: entry.central_header_start(),
        });
    }

    if let Some(root) = stage {
        if let Some((_, error)) = first_meta_err { return Err(error); }
        let cook = metas.iter().any(|m| !m.is_dir && cook_input(&m.name));
        crate::mod_size::room(root, 0, expanded, cook, zip_len as u64)?;
    }

    // Phase 2: per-entry `by_index`, inflate/CRC/size/hash, local header & directory end (+ optional whole-file SHA-256).
    let work_len = first_meta_err.as_ref().map_or(zip_len, |(idx, _)| idx + 1);
    // Entries are read behind one pass over the file. Without a hash to make, the pass is only there for that: not for a
    // small package, nor on one thread, where the entries are one stream already.
    let threads = inflate && workers > 1 && reader.len() >= fast_read::PARALLEL_MIN_BYTES;
    let do_whole = first_meta_err.is_none() && (hash_whole_file || (threads && zip_len >= fast_read::PARALLEL_MIN_ENTRIES));
    let mut starts: Vec<u64> = metas.iter().map(|m| m.header_start).chain([zip.central_directory_start()]).collect();
    starts.sort_unstable();
    let behind = |m: &EntryMeta| {
        let next = starts[starts.partition_point(|s| *s <= m.header_start).min(starts.len() - 1)];
        next.saturating_add(fast_read::ZIP_BUF_BYTES as u64).min(reader.len()) // what a full buffer reads beyond its end
    };
    let pass = fast_read::Pass::new();
    let meta_err_idx = first_meta_err.as_ref().map(|(idx, _)| *idx);
    let offset = usize::from(do_whole);
    let eff_workers = if inflate { workers } else { 1 };
    let min_items = if do_whole { 2 } else { fast_read::PARALLEL_MIN_ENTRIES };

    let abort_whole = AtomicBool::new(false);
    let whole_slot: Mutex<Option<String>> = Mutex::new(None);
    let manifest_slot: Mutex<Option<Vec<u8>>> = Mutex::new(None);
    let slots: Vec<Mutex<Option<Option<(String, u64)>>>> = if hash_entries && first_meta_err.is_none() {
        (0..zip_len).map(|_| Mutex::new(None)).collect()
    } else {
        Vec::new()
    };

    let run = fast_read::run_indexed_with(
        work_len + offset,
        reader.len(),
        min_items,
        eff_workers,
        stop,
        || (zip.clone(), reader.clone()),
        |item, (w_zip, w_headers), _, buf, check| {
            if do_whole && item == 0 {
                let sha = reader.pass_over(hash_whole_file, &pass, buf, bytes, check, &abort_whole)?;
                *whole_slot.lock().unwrap_or_else(|e| e.into_inner()) = sha;
                return Ok(());
            }
            let i = item - offset;
            if meta_err_idx == Some(i) {
                if let Err(e) = w_zip.by_index(i).map_err(zip_error) {
                    abort_whole.store(true, Ordering::Release);
                    return Err(e);
                }
                return Ok(());
            }
            if do_whole && inflate && !pass.wait_for(behind(&metas[i]), check) {
                return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln."));
            }
            let (sha_size, cap) = match check_one_entry(
                w_zip, w_headers, i, zip_len, &metas[i], inflate, hash_entries, capture_manifest, stage, bytes, buf, check,
            ) {
                Ok(v) => v,
                Err(e) => {
                    if e.code != ErrorCode::Canceled { abort_whole.store(true, Ordering::Release); }
                    return Err(e);
                }
            };
            if let Some(bytes) = cap { *manifest_slot.lock().unwrap_or_else(|e| e.into_inner()) = Some(bytes); }
            if !slots.is_empty() { *slots[i].lock().unwrap_or_else(|e| e.into_inner()) = Some(sha_size); }
            Ok(())
        },
    );
    if run.as_ref().is_err_and(|e| e.code == ErrorCode::Canceled) {
        return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln."));
    }
    if overlap_later { overlaps(&mut zip)?; } // comes before every other fault of the package
    run?;
    if let Some((_, err)) = first_meta_err {
        return Err(err);
    }
    if inflate && !reader.unchanged() {
        return Err(Error::new(ErrorCode::HashMismatch, "the package changed while it was read"));
    }
    let whole_sha256 = whole_slot.into_inner().unwrap_or_else(|e| e.into_inner());
    let manifest = manifest_slot.into_inner().unwrap_or_else(|e| e.into_inner());
    let mut entries = Vec::new();
    if hash_entries {
        entries.reserve(zip_len);
        for (meta, slot) in metas.into_iter().zip(slots) {
            entries.push((meta.name, slot.into_inner().unwrap_or_else(|e| e.into_inner()).expect("checked")));
        }
    }

    #[cfg(feature = "cooktools")]
    let stamp = if hash_whole_file {
        // here the change time does count: what is handed on to the cook must be the very file that was read
        let id = Some(reader.identity()).filter(fast_read::FileIdentity::is_strong);
        id.and_then(|id| {
            let hash = hash_directory(reader.clone(), zip.central_directory_start())?;
            (fast_read::FileIdentity::of_path(path) == Some(id)).then_some((id, hash))
        })
    } else {
        None
    };

    for (key, dir) in &names {
        if !dir {
            let prefix = format!("{key}/");
            if names.range(prefix.clone()..).next().is_some_and(|(other, _)| other.starts_with(&prefix)) {
                return Err(Error::invalid(format!(".kiln entry is both file and directory: {key}")));
            }
        }
    }
    Ok(InspectedArchive {
        zip,
        whole_sha256,
        entries,
        manifest,
        #[cfg(feature = "cooktools")]
        stamp,
    })
}

#[cfg(feature = "zip")]
fn zip_error(e: zip::result::ZipError) -> Error { Error::new(ErrorCode::Parse, format!(".kiln: {e}")) }

/// Integrity check used before the import's legacy folder/zip policy limits. Packages have their own declared bounds.
#[cfg(feature = "zip")]
pub fn validate(path: &Path) -> Result<()> { archive(path).map(|_| ()) }
#[cfg(feature = "zip")]
pub(crate) fn validate_with(path: &Path, progress: &mut dyn crate::task::Progress) -> Result<()> {
    inspect_progress(path, InspectMode::VerifyOnly { capture_manifest: false }, &|| false, progress).map(|_| ())
}
#[cfg(not(feature = "zip"))]
pub(crate) fn validate_with(path: &Path, _: &mut dyn crate::task::Progress) -> Result<()> { validate(path) }
#[cfg(not(feature = "zip"))]
pub fn validate(_: &Path) -> Result<()> { Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support")) }

/// Read the same manifest (including its encoding) that the host reads. No extraction for an inventory scan.
#[cfg(feature = "zip")]
pub(crate) fn manifest(path: &Path) -> Result<crate::manifest::KilnManifest> {
    manifest_until(path, &|| false)
}

/// [`validate`] and [`manifest`] in one pass over the entries, asking `stop` as it goes ([`archive_until`]): for a
/// download the player may give up on while it is checked (crate::install_link).
#[cfg(feature = "zip")]
pub(crate) fn manifest_until(path: &Path, stop: &dyn Fn() -> bool) -> Result<crate::manifest::KilnManifest> {
    manifest_with(path, stop, &mut crate::task::NoProgress)
}

#[cfg(feature = "zip")]
pub(crate) fn manifest_with(path: &Path, stop: &dyn Fn() -> bool, progress: &mut dyn crate::task::Progress) -> Result<crate::manifest::KilnManifest> {
    let mut inspected = inspect_progress(path, InspectMode::VerifyOnly { capture_manifest: true }, stop, progress)?;
    let bytes = match inspected.manifest {
        Some(b) => b,
        None => {
            let _ = inspected.zip.by_name(crate::manifest::KILN_MANIFEST).map_err(zip_error)?;
            return Err(Error::invalid(".kiln manifest length mismatch"));
        }
    };
    let parsed = crate::manifest::parse_kiln(&crate::manifest::decode_text(&bytes))?;
    library_inventory(&parsed, &mut inspected.zip)?;
    Ok(parsed)
}

/// For the picker only. Publication and staging still check every entry and the declared inventory.
#[cfg(feature = "zip")]
pub(crate) fn preview_manifest(path: &Path, progress: &mut dyn crate::task::Progress) -> Result<crate::manifest::KilnManifest> {
    preview_zip_manifest(&mut archive_checked(path, &|| progress.canceled(), false)?)
}

/// Read just a ZIP's root manifest for display. This does not establish that the mod can be installed.
#[cfg(feature = "zip")]
pub fn preview_zip_manifest<R: std::io::Read + std::io::Seek>(zip: &mut zip::ZipArchive<R>) -> Result<crate::manifest::KilnManifest> {
    use std::io::Read;
    let entry = zip.by_name(crate::manifest::KILN_MANIFEST).map_err(zip_error)?;
    let size = entry.size();
    if size > 4 << 20 { return Err(Error::invalid("The mod manifest is larger than 4 MiB.")); }
    let mut bytes = Vec::new();
    entry.take(size.saturating_add(1)).read_to_end(&mut bytes)?;
    if bytes.len() as u64 != size { return Err(Error::invalid(".kiln manifest length mismatch")); }
    crate::manifest::parse_kiln(&crate::manifest::decode_text(&bytes))
}

#[cfg(feature = "zip")]
fn library_inventory<R: std::io::Read + std::io::Seek>(m: &crate::manifest::KilnManifest, zip: &mut zip::ZipArchive<R>) -> Result<()> {
    if m.libraries.is_none() { return Ok(()); }
    let names = zip.file_names().map(|name| name.map(|s| s.into_owned()).map_err(zip_error))
        .collect::<Result<std::collections::BTreeSet<_>>>()?;
    crate::community_libraries::inventory(m, &names, |name|
        crate::community_libraries::descriptor(zip.by_name(name).map_err(zip_error)?, name))
}
#[cfg(not(feature = "zip"))]
pub(crate) fn manifest(_: &Path) -> Result<crate::manifest::KilnManifest> { Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support")) }

/// Review a single explicitly named registry input without extracting its payload.
/// A declaration cannot contain any code. The alternative is one managed contributor
/// assembly (and optionally its symbols), explicitly shown as code in the preview.
#[cfg(feature = "zip")]
pub(crate) fn registry_input(path: &Path, file: &str, code: bool) -> Result<Option<serde_json::Value>> {
    use crate::manifest;
    use std::io::Read;
    let mut zip = archive(path)?;
    let symbols = file.strip_suffix(".dll").filter(|_| code).map(|name| format!("{name}.pdb"));
    let mut payload = false;
    for name in zip.file_names() {
        let name = name.map_err(zip_error)?;
        if name == file { payload = true; }
        else if name != manifest::KILN_MANIFEST && Some(name.as_ref()) != symbols.as_deref() {
            return Err(Error::invalid(format!("Unexpected registry input file: {name}. Select only the declared payload.")));
        }
    }
    if !payload { return Err(Error::invalid(format!("The registry input is missing {file}."))); }
    let mut raw = Vec::new();
    zip.by_name(manifest::KILN_MANIFEST).map_err(zip_error)?.take(256 * 1024 + 1).read_to_end(&mut raw)?;
    if raw.len() > 256 * 1024 || manifest::gate_generation(&manifest::decode_text(&raw))? != 1 {
        return Err(Error::invalid("A registry input requires a Gate 1 manifest of at most 256 KiB."));
    }
    let entry = zip.by_name(file).map_err(zip_error)?;
    if code {
        if entry.size() == 0 { return Err(Error::invalid("The registry contributor assembly is empty.")); }
        Ok(None)
    } else {
        crate::community_libraries::descriptor(entry, file).map(Some)
    }
}
#[cfg(not(feature = "zip"))]
pub(crate) fn registry_input(_: &Path, _: &str, _: bool) -> Result<Option<serde_json::Value>> {
    Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support"))
}

/// Visit selected entries one at a time. Never retain a package's combined DLL and JSON bytes.
#[cfg(feature = "zip")]
pub(crate) fn visit_files(path: &Path, want: &dyn Fn(&str) -> bool,
    mut visit: impl FnMut(String, &mut dyn std::io::Read) -> Result<()>) -> Result<()> {
    use std::io::Read;
    let mut zip = archive(path)?;
    for i in 0..zip.len() {
        let entry = zip.by_index(i).map_err(zip_error)?;
        let name = entry.name().map_err(zip_error)?.into_owned();
        if entry.is_dir() || !want(&name) { continue; }
        let size = entry.size();
        let mut reader = entry.take(size.saturating_add(1));
        visit(name, &mut reader)?;
        if reader.limit() != 1 { return Err(Error::invalid(".kiln entry size mismatch")); }
    }
    Ok(())
}
#[cfg(not(feature = "zip"))]
pub(crate) fn visit_files(_: &Path, _: &dyn Fn(&str) -> bool,
    _: impl FnMut(String, &mut dyn std::io::Read) -> Result<()>) -> Result<()> {
    Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support"))
}

/// One small file entry of a package (`name` exactly), read straight from it: None when there is none, it is a folder or a
/// link, it says it is over `max` bytes, or it does not hold the size it says. Nothing is extracted (launcher-icon.png:
/// mod_icons::read_package).
#[cfg(feature = "zip")]
pub(crate) fn small_entry(path: &Path, name: &str, max: u64) -> Option<Vec<u8>> {
    small_entry_of(&mut zip::ZipArchive::new(std::fs::File::open(path).ok()?).ok()?, name, max)
}
#[cfg(feature = "zip")]
fn small_entry_of(zip: &mut zip::ZipArchive<std::fs::File>, name: &str, max: u64) -> Option<Vec<u8>> {
    use std::io::Read;
    let entry = zip.by_name(name).ok()?;
    let size = entry.size();
    if entry.is_dir() || entry.is_symlink() || size > max { return None; }
    let mut bytes = Vec::with_capacity(size as usize);
    entry.take(size + 1).read_to_end(&mut bytes).ok()?;
    (bytes.len() as u64 == size).then_some(bytes)
}
#[cfg(not(feature = "zip"))]
pub(crate) fn small_entry(_: &Path, _: &str, _: u64) -> Option<Vec<u8>> { None }

/// A package's file, open only while something is read from it: on Windows an open file keeps its folder from being
/// moved or removed, and an update, a removal or a cook of the mod must not wait for a reader.
#[cfg(feature = "zip")]
struct Handle {
    path: std::path::PathBuf,
    stamp: Stamp,
    file: Option<std::fs::File>,
}
#[cfg(feature = "zip")]
type Stamp = (u64, Option<std::time::SystemTime>);
#[cfg(feature = "zip")]
fn stamp(m: &std::fs::Metadata) -> Stamp { (m.len(), m.modified().ok()) }

/// The [`Handle`] as the zip reader uses it (it seeks to an absolute place before it reads an entry).
#[cfg(feature = "zip")]
struct Reopening(std::rc::Rc<std::cell::RefCell<Handle>>);
#[cfg(feature = "zip")]
impl Reopening {
    fn with<T>(&self, f: impl FnOnce(&mut std::fs::File) -> std::io::Result<T>) -> std::io::Result<T> {
        let mut h = self.0.borrow_mut();
        if h.file.is_none() {
            let file = std::fs::File::open(&h.path)?;
            // the directory read before is this file's only while it is the same file
            if stamp(&file.metadata()?) != h.stamp { return Err(std::io::Error::other("the package changed while it was read")); }
            h.file = Some(file);
        }
        f(h.file.as_mut().unwrap())
    }
}
#[cfg(feature = "zip")]
impl std::io::Read for Reopening {
    fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> { self.with(|f| f.read(buf)) }
}
#[cfg(feature = "zip")]
impl std::io::Seek for Reopening {
    fn seek(&mut self, to: std::io::SeekFrom) -> std::io::Result<u64> { self.with(|f| f.seek(to)) }
}

/// A package opened to read single entries of it (the Editor's art: gameart::mod_tree; the pack editors): after the
/// checks an install makes of its names, links and headers ([`archive_checked`]), one entry at a time, each checked for
/// its size and CRC as it is read. Entries nobody asks for are not read, nothing is extracted, and the file is not kept
/// open in between.
#[cfg(feature = "zip")]
pub(crate) struct Reader {
    zip: zip::ZipArchive<Reopening>,
    handle: std::rc::Rc<std::cell::RefCell<Handle>>,
    /// Every file entry by its name, with its size.
    files: std::collections::BTreeMap<String, u64>,
    /// Each name by its folded form ([`crate::modpack::pack::fold_name`]; the checks let no two share one).
    folded: std::collections::HashMap<String, String>,
    /// What it has read so far, in bytes (at most [`Reader::MAX_READ`]).
    spent: u64,
}

#[cfg(feature = "zip")]
impl Reader {
    /// The editor and artwork previews can retain several entries in memory. Keep their cumulative read budget
    /// independent of the package size. Installation, copying and cooking do not use this reader.
    const MAX_READ: u64 = 1 << 30;

    /// `stop`: as [`archive_until`] asks it.
    pub(crate) fn open(path: &Path, stop: &dyn Fn() -> bool) -> Result<Reader> {
        let stamp = stamp(&std::fs::metadata(path)?);
        drop(archive_checked(path, stop, false)?);
        let handle = std::rc::Rc::new(std::cell::RefCell::new(Handle { path: path.to_path_buf(), stamp, file: None }));
        let mut zip = zip::ZipArchive::new(Reopening(handle.clone())).map_err(zip_error)?;
        let (mut files, mut folded) = (std::collections::BTreeMap::new(), std::collections::HashMap::new());
        for i in 0..zip.len() {
            let entry = zip.by_index(i).map_err(zip_error)?;
            if !entry.is_dir() {
                let name = entry.name().map_err(zip_error)?.into_owned();
                folded.insert(crate::modpack::pack::fold_name(&name), name.clone());
                files.insert(name, entry.size());
            }
        }
        handle.borrow_mut().file = None;
        Ok(Reader { zip, handle, files, folded, spent: 0 })
    }

    pub(crate) fn files(&self) -> &std::collections::BTreeMap<String, u64> {
        &self.files
    }

    /// The file entry `name` means, by its own name: upper and lower case count alike, as in the folder the game unpacks a
    /// package into (Windows, and Wine).
    pub(crate) fn find(&self, name: &str) -> Option<&str> {
        match self.files.get_key_value(name) {
            Some((name, _)) => Some(name),
            None => self.folded.get(&crate::modpack::pack::fold_name(name)).map(String::as_str),
        }
    }

    /// The bytes of the file entry `name` ([`Reader::find`]) when it is at most `max` bytes.
    pub(crate) fn read(&mut self, name: &str, max: u64) -> Result<Vec<u8>> {
        let name = self.find(name).ok_or_else(|| Error::not_found("not a file of the package"))?.to_string();
        let read = self.read_entry(&name, max);
        self.handle.borrow_mut().file = None;
        read
    }

    fn read_entry(&mut self, name: &str, max: u64) -> Result<Vec<u8>> {
        use std::io::Read;
        let entry = self.zip.by_name(name).map_err(zip_error)?;
        let size = entry.size();
        if size > max { return Err(Error::invalid(format!("larger than {} MB", (max >> 20).max(1)))); }
        if self.spent.saturating_add(size) > Self::MAX_READ {
            return Err(Error::invalid(format!("Kiln reads at most {} MB of one package here", Self::MAX_READ >> 20)));
        }
        let mut bytes = Vec::new();
        // to its end, which checks the CRC
        let read = entry.take(size.saturating_add(1)).read_to_end(&mut bytes);
        self.spent += bytes.len() as u64;
        read?;
        if bytes.len() as u64 != size { return Err(Error::invalid(format!(".kiln entry size mismatch: {name}"))); }
        Ok(bytes)
    }
}

/// What a package says it holds, from its directory alone: its entry names, and its kiln.mod.json when that is at most
/// `max` bytes. Nothing is checked: this only decides which packages to open ([`Reader::open`] checks them). None: not a
/// zip that can be read.
#[cfg(feature = "zip")]
pub(crate) fn peek(path: &Path, max: u64) -> Option<(Vec<String>, Option<Vec<u8>>)> {
    let mut zip = zip::ZipArchive::new(std::fs::File::open(path).ok()?).ok()?;
    let names = zip.file_names().filter_map(|n| n.ok().map(|n| n.to_string())).collect();
    Some((names, small_entry_of(&mut zip, crate::manifest::KILN_MANIFEST, max)))
}
#[cfg(not(feature = "zip"))]
pub(crate) fn peek(_: &Path, _: u64) -> Option<(Vec<String>, Option<Vec<u8>>)> { None }

/// SHA-256 of a package's directory (each entry's name, size and CRC, and nothing of the entries themselves): it tells
/// two packages of the same size and time apart without reading them. None: not a zip that can be read.
#[cfg(feature = "zip")]
pub(crate) fn directory_hash(path: &Path) -> Option<String> {
    let file = std::fs::File::open(path).ok()?;
    let at = zip::ZipArchive::new(file.try_clone().ok()?).ok()?.central_directory_start();
    hash_directory(file, at)
}

#[cfg(feature = "zip")]
fn hash_directory(mut file: impl std::io::Read + std::io::Seek, at: u64) -> Option<String> {
    use sha2::{Digest, Sha256};
    file.seek(std::io::SeekFrom::Start(at)).ok()?;
    let mut digest = Sha256::new();
    let mut buf = [0; 32 * 1024];
    loop {
        let n = file.read(&mut buf).ok()?;
        if n == 0 { return Some(crate::hash::hex(&digest.finalize())); }
        digest.update(&buf[..n]);
    }
}
#[cfg(not(feature = "zip"))]
pub(crate) fn directory_hash(_: &Path) -> Option<String> { None }

/// A data pack's files in a package (`content/<name>` with one of the extensions `ext`, in lower case), sorted by name, for
/// what reads a mod's data without the game (the pack editor's names, the Editor's level cap). `Err`: the package cannot
/// be read, one of the files is over `max_file` bytes, or there are more than `max_files`.
#[cfg(feature = "zip")]
pub fn content_files(path: &Path, ext: &[&str], max_files: usize, max_file: u64) -> Result<Vec<(String, Vec<u8>)>> {
    let mut reader = Reader::open(path, &|| false)?;
    let names: Vec<String> = reader.files().keys().filter(|n| {
        let n = crate::modpack::pack::fold_name(n);
        n.strip_prefix("content/").is_some_and(|rest| !rest.contains('/')
            && Path::new(rest).extension().and_then(|x| x.to_str()).is_some_and(|x| ext.contains(&x)))
    }).cloned().collect();
    if names.len() > max_files { return Err(Error::invalid(format!("more than {max_files} content files"))); }
    names.into_iter().map(|n| reader.read(&n, max_file).map(|b| (n, b))).collect()
}
#[cfg(not(feature = "zip"))]
pub fn content_files(_: &Path, _: &[&str], _: usize, _: u64) -> Result<Vec<(String, Vec<u8>)>> {
    Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support"))
}

/// The mod id the kiln.mod.json of a mod (its folder, or its package, unchecked: [`peek`]) says.
pub fn id_of(path: &Path) -> Option<String> {
    let manifest = if path.is_dir() { crate::quick::read_in_memory(&path.join(crate::manifest::KILN_MANIFEST)).ok()? } else { peek(path, 4 << 20)?.1? };
    crate::manifest::parse_kiln(&crate::manifest::decode_text(&manifest)).ok().map(|m| m.id)
}

/// Whether a file entry of a package (its name as the package holds it) is something to cook: a recipe
/// (`<folder>/cook.json`) or blocks (`blocks/<name>.json`), as `cook::has_recipe` says of a folder.
fn cook_input(name: &str) -> bool {
    name.split_once('/').is_some_and(|(top, rest)| {
        !rest.contains('/') && (rest == "cook.json" || (top == "blocks" && Path::new(rest).extension().is_some_and(|x| x == "json")))
    })
}

/// (a 32.25 review leftover) Whether the package may have something to cook ([`Content::cookable`]'s rule), from the
/// names in its central directory alone: nothing of it is read, hashed or checked. `false`: nothing to cook, so
/// [`content`] (which hashes the whole file and every entry) need not run: Play asks this of every enabled package each
/// time. `true`: something to cook, or a directory that cannot be read (then [`content`] gives the real answer).
#[cfg(feature = "zip")]
pub fn may_cook(path: &Path) -> bool {
    let Ok(file) = std::fs::File::open(path) else { return true };
    let Ok(zip) = zip::ZipArchive::new(file) else { return true };
    zip.file_names().any(|name| match name {
        Ok(n) => !n.ends_with('/') && cook_input(&n),
        Err(_) => true,
    })
}
#[cfg(not(feature = "zip"))]
pub fn may_cook(_: &Path) -> bool { true }

/// The runtime's logical kdh1: NFC paths sorted by UTF-8, dot components skipped, and a managed mod's
/// assets/cooked omitted. ZIP order, compression, timestamps and mirrored Library metadata do not count.
#[cfg(feature = "zip")]
pub fn logical_hash(path: &Path) -> Result<String> {
    logical_hash_with(path, &mut crate::task::NoProgress)
}

#[cfg(feature = "zip")]
pub(crate) fn logical_hash_with(path: &Path, progress: &mut dyn crate::task::Progress) -> Result<String> {
    let mode = InspectMode::HashEntries { capture_manifest: false, hash_whole_file: false };
    let inspected = inspect_progress(path, mode, &|| false, progress)?;
    let records = inspected.entries.into_iter().filter_map(|(path, sha_size)| {
        let (sha256, size) = sha_size?;
        Some(crate::hash::Record { path, size, sha256 })
    });
    crate::hash::mod_identity_records(records)
}
#[cfg(not(feature = "zip"))]
pub fn logical_hash(_: &Path) -> Result<String> { Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support")) }

/// The game's own readers (kiln.assets, kiln-vfx, Kiln.Audio, ...) read a package's files from the folder Kiln.Host
/// unpacks it into (managed/Kiln.Host/ModPackageCache.cs): `<data folder>/<id>/.kiln-content/<SHA-256 of the
/// package's bytes>`, every entry as the package holds it, each file read-only. A cook writes a package's
/// `assets/cooked` there, never into the package: the host keeps what is there besides the package's own entries
/// (it checks those as ever), as [`Content::complete`] does here.
pub const CONTENT: &str = ".kiln-content";

/// `assets/<this><hex>` of a mod's folder: the cooked files a cook that runs, or one that was killed, set aside.
pub(crate) const PREV_PREFIX: &str = ".kiln-cooked-prev-";

/// A package as the host unpacks it: [`content`].
#[derive(Debug, Clone)]
pub struct Content {
    /// SHA-256 of the package's bytes: its folder's name under `.kiln-content`.
    pub sha256: String,
    pub id: String,
    pub name: String,
    /// The logical identity (kdh1, as [`logical_hash`]).
    pub identity: String,
    /// The `kiln` range its manifest asks for in `dependencies`.
    pub kiln: Option<String>,
    /// Each entry by its name in the package (a folder's ends with `/`), a file's with its (SHA-256, size).
    entries: std::collections::BTreeMap<String, Option<(String, u64)>>,
}

/// What a cook leaves in a package's folder that the package does not hold: `assets/cooked` and what is in it (and
/// the `assets` folder around it, for a package without one). The same rule as Kiln.Host's `ModPackageCache.Complete`.
fn cook_output(name: &str, dir: bool) -> bool {
    (name == "assets" && dir) || name == crate::hash::COOKED || crate::hash::is_cooked_key(name)
}

#[cfg(feature = "zip")]
pub(crate) fn copy_hashed_until(
    from: &mut impl std::io::Read,
    to: &mut impl std::io::Write,
    declared: u64,
    buf: &mut [u8],
    stop: &dyn Fn() -> bool,
) -> Result<(String, u64)> {
    use sha2::{Digest, Sha256};
    use std::io::Read;
    let (mut digest, mut size, mut since) = (Sha256::new(), 0u64, 0u64);
    let mut reader = from.take(declared.saturating_add(1));
    loop {
        let n = match reader.read(buf) {
            Ok(0) if size == declared => return Ok((crate::hash::hex(&digest.finalize()), size)),
            Ok(n) if n == 0 || n as u64 > declared - size => return Err(Error::invalid("archive entry size mismatch")),
            Ok(n) => n,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(e.into()),
        };
        digest.update(&buf[..n]);
        to.write_all(&buf[..n])?;
        size += n as u64;
        since += n as u64;
        if since >= fast_read::STOP_EVERY_BYTES {
            since = 0;
            if stop() {
                return Err(Error::new(ErrorCode::Canceled, "Canceled while unpacking the .kiln."));
            }
        }
    }
}

/// Whether a running game may be reading the unpacked folder `root`: Kiln.Host holds `<root>.use` open while it does
/// (managed/Kiln.Host/ModPackageCache.cs) and reads the files there, so such a folder stays as it is. Asked of the folder
/// itself, so every caller of [`Content::unpack`] has the rule.
#[cfg(feature = "zip")]
fn in_use(root: &Path) -> bool {
    let mut lease = root.as_os_str().to_owned();
    lease.push(".use");
    held(Path::new(&lease))
}

#[cfg(all(feature = "zip", windows))]
fn held(file: &Path) -> bool {
    use std::os::windows::fs::OpenOptionsExt;
    // shared with nobody: refused (32, ERROR_SHARING_VIOLATION) while anyone has it open
    matches!(std::fs::OpenOptions::new().read(true).share_mode(0).open(file), Err(e) if e.raw_os_error() == Some(32))
}

/// Under Wine or Proton no lock shows what the game holds, but its wineserver has the file's descriptor (a native
/// Kiln.Host has it too). Another user's processes cannot be looked at.
#[cfg(all(feature = "zip", target_os = "linux"))]
fn held(file: &Path) -> bool {
    use std::os::unix::fs::MetadataExt;
    let Ok(want) = std::fs::metadata(file) else { return false };
    std::fs::read_dir("/proc").into_iter().flatten().flatten()
        .filter(|p| p.file_name().to_str().is_some_and(|n| n.bytes().all(|b| b.is_ascii_digit())))
        .flat_map(|p| std::fs::read_dir(p.path().join("fd")).into_iter().flatten().flatten())
        .any(|fd| std::fs::metadata(fd.path()).is_ok_and(|m| m.dev() == want.dev() && m.ino() == want.ino()))
}

#[cfg(all(feature = "zip", not(any(windows, target_os = "linux"))))]
fn held(_: &Path) -> bool { false }

/// Reads a package (validated as an install does) for its unpacked folder.
#[cfg(feature = "zip")]
pub fn content(path: &Path) -> Result<Content> {
    content_until(path, fast_read::play_workers(), &|| false)
}

#[cfg(feature = "zip")]
pub(crate) fn content_until(path: &Path, workers: usize, stop: &dyn Fn() -> bool) -> Result<Content> {
    let inspected = inspect_archive(
        path,
        InspectMode::HashEntries { capture_manifest: true, hash_whole_file: true },
        workers,
        stop,
        None,
    )?;
    content_from_inspected(inspected)
}

#[cfg(all(feature = "zip", feature = "cooktools"))]
pub(crate) fn content_stamped(
    path: &Path,
    workers: usize,
    stop: &dyn Fn() -> bool,
) -> Result<(Content, Option<fast_read::handoff::Stamp>)> {
    let mut inspected = inspect_archive(
        path,
        InspectMode::HashEntries { capture_manifest: true, hash_whole_file: true },
        workers,
        stop,
        None,
    )?;
    let stamp = inspected.stamp.take();
    Ok((content_from_inspected(inspected)?, stamp))
}

#[cfg(all(feature = "zip", feature = "cooktools"))]
pub(crate) fn same_package(path: &Path, stamp: &fast_read::handoff::Stamp) -> bool {
    stamp.0.is_strong()
        && fast_read::FileIdentity::of_path(path).is_some_and(|now| now == stamp.0)
        && directory_hash(path).as_deref() == Some(stamp.1.as_str())
}

/// On the first cook the files we inflate for inspection are exactly the ones we need on disk.
/// Keep them in a private folder until all checks pass. A warm or damaged install uses the usual
/// unpacker, with its checks for existing cooks, recovery folders and running games.
#[cfg(all(feature = "zip", feature = "cooktools"))]
pub(crate) fn first_cook(
    path: &Path,
    data: &Path,
    stopped: &dyn Fn() -> Result<()>,
) -> Result<Option<(Content, std::path::PathBuf)>> {
    // parse_kiln validates the id. Only use it to reserve the usual unpacking area.
    // Check the manifest again in the full pass before publishing anything.
    let Ok(file) = std::fs::File::open(path) else { return Ok(None) };
    let Ok(mut headers) = zip::ZipArchive::new(file) else { return Ok(None) };
    let Some(bytes) = small_entry_of(&mut headers, crate::manifest::KILN_MANIFEST, 4 << 20) else { return Ok(None) };
    let Ok(hint) = crate::manifest::parse_kiln(&crate::manifest::decode_text(&bytes)) else { return Ok(None) };
    let dir = data.join(&hint.id);
    let parent = dir.join(CONTENT);
    if parent.try_exists().unwrap_or(true) {
        return Ok(None);
    }
    if headers.file_names().any(|n| n.map_or(true, |n| crate::hash::is_cooked_key(n.trim_end_matches('/')))) || stopped().is_err() {
        return Ok(None);
    }
    drop(headers);
    // Reserve .kiln-content exclusively. On a link or a competing unpack go through
    // the usual unpacker. Remove only empty folders we created on failure.
    let random = crate::hash::hex(&crate::util::random_bytes::<6>()?);
    let made_data = std::fs::create_dir(data).is_ok();
    let made_dir = std::fs::create_dir(&dir).is_ok();
    let reserved = (made_dir || std::fs::symlink_metadata(&dir).is_ok_and(|m| m.is_dir() && !crate::hash::is_reparse_point(&m)))
        && std::fs::create_dir(&parent).is_ok();
    let stage = if reserved {
        crate::library::TempDir::create_new(parent.join(format!(".tmp-{random}"))).ok()
    } else {
        None
    };
    let result = (|| {
        let Some(stage) = &stage else { return Ok(None) };
        let mut checked = match inspect_archive(path, InspectMode::Stage(stage.path()), fast_read::play_workers(), &|| false, None) {
            Ok(checked) => checked,
            Err(e) if e.code == ErrorCode::HashMismatch || crate::quick::is_disk_space_error(&e) => return Err(e),
            Err(_) => return Ok(None), // retry without staging to preserve the normal error order
        };
        let Some(stamp) = checked.stamp.take() else { return Ok(None) };
        let c = content_from_inspected(checked)?;
        if c.ships_cooked() || c.id != hint.id {
            return Ok(None);
        }
        let folder = c.folder(data);
        stopped()?;
        if !same_package(path, &stamp) {
            return Err(Error::new(ErrorCode::HashMismatch, "the package changed while it was read"));
        }
        if !std::fs::symlink_metadata(&parent).is_ok_and(|m| m.is_dir() && !crate::hash::is_reparse_point(&m))
            || std::fs::symlink_metadata(&folder).is_ok() || std::fs::rename(stage.path(), &folder).is_err()
        {
            return Ok(None);
        }
        fast_read::handoff::put(path, stamp, c.clone());
        Ok(Some((c, folder)))
    })();
    if matches!(result, Ok(Some(_))) {
        stage.unwrap().keep();
    } else {
        if let Some(stage) = stage {
            let _ = crate::util::make_tree_writable(stage.path());
        }
        if reserved { let _ = std::fs::remove_dir(&parent); }
        if made_dir { let _ = std::fs::remove_dir(&dir); }
        if made_data { let _ = std::fs::remove_dir(data); }
    }
    result
}

#[cfg(feature = "zip")]
fn content_from_inspected(inspected: InspectedArchive) -> Result<Content> {
    let sha256 = inspected.whole_sha256.expect("whole file hashed");
    let manifest = inspected.manifest.ok_or_else(|| Error::invalid(".kiln has no kiln.mod.json"))?;
    let m = crate::manifest::parse_kiln(&crate::manifest::decode_text(&manifest))?;
    let kiln = m.kiln_range().map(str::to_owned);
    let mut entries = std::collections::BTreeMap::new();
    let mut records = Vec::with_capacity(inspected.entries.len());
    for (name, sha_size) in inspected.entries {
        if let Some((ref sha, size)) = sha_size {
            records.push(crate::hash::Record { path: name.clone(), size, sha256: sha.clone() });
        }
        entries.insert(name, sha_size);
    }
    Ok(Content { sha256, id: m.id, name: m.name, identity: crate::hash::mod_identity_records(records)?, kiln, entries })
}
#[cfg(not(feature = "zip"))]
pub fn content(_: &Path) -> Result<Content> { Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support")) }
#[cfg(all(not(feature = "zip"), feature = "cooktools"))]
pub(crate) fn content_until(_: &Path, _: usize, _: &dyn Fn() -> bool) -> Result<Content> {
    Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support"))
}

impl Content {
    /// Its folder in a game whose mods keep their data in `data` (`kiln/data`, or the profile's data folder).
    pub fn folder(&self, data: &Path) -> std::path::PathBuf {
        data.join(&self.id).join(CONTENT).join(&self.sha256)
    }

    /// Something to cook, as `cook::has_recipe` says of a folder: a recipe (`<folder>/cook.json`) or blocks.
    pub fn cookable(&self) -> bool {
        self.entries.iter().filter(|(_, f)| f.is_some()).any(|(n, _)| cook_input(n))
    }

    /// The package ships files in `assets/cooked` itself (`kiln pack` leaves them out): the host keeps those exactly,
    /// so a cook there would be undone at every start.
    pub fn ships_cooked(&self) -> bool {
        self.entries.keys().any(|n| crate::hash::is_cooked_key(n.trim_end_matches('/')))
    }

    /// Whether `root` holds the package as Kiln.Host unpacks it (then the host keeps it, with a cook's outputs): every
    /// entry, each file read-only with the package's bytes, nothing else besides what a cook makes, no link anywhere.
    pub fn complete(&self, root: &Path) -> bool {
        self.holds(root, false)
    }

    /// [`Content::complete`]; with `set_aside` also when a cook's set-aside lies there (`assets/.kiln-cooked-prev-*`, not
    /// looked into): it may hold the only cooked files the mod has, which unpacking the package again would delete.
    pub(crate) fn holds(&self, root: &Path, set_aside: bool) -> bool {
        self.holds_until(root, set_aside, fast_read::play_workers(), &|| false).unwrap_or(false)
    }

    /// [`Content::holds`], hashing package files across up to `workers` threads; returns `None` if `stop()` fired.
    pub(crate) fn holds_until(&self, root: &Path, set_aside: bool, workers: usize, stop: &dyn Fn() -> bool) -> Option<bool> {
        let plain = |m: &std::fs::Metadata| !m.file_type().is_symlink() && !crate::hash::is_reparse_point(m);
        if !std::fs::symlink_metadata(root).is_ok_and(|m| m.is_dir() && plain(&m)) {
            return Some(false);
        }
        let mut expected = std::collections::HashSet::new();
        for name in self.entries.keys() {
            let mut key = name.trim_end_matches('/');
            while expected.insert(key.to_string()) && let Some(i) = key.rfind('/') {
                key = &key[..i];
            }
        }
        let mut to_hash: Vec<(std::path::PathBuf, &str, Option<u64>, u64)> = Vec::new();
        let mut pending = vec![(root.to_path_buf(), String::new())];
        while let Some((dir, prefix)) = pending.pop() {
            if stop() {
                return None;
            }
            let Ok(list) = std::fs::read_dir(&dir) else { return Some(false) };
            for e in list {
                let Some((path, meta, name)) = e.ok().and_then(|e| {
                    let name = e.file_name().to_str().map(|n| if prefix.is_empty() { n.to_string() } else { format!("{prefix}/{n}") })?;
                    Some((e.path(), std::fs::symlink_metadata(e.path()).ok()?, name))
                }) else { return Some(false) };
                if !plain(&meta) {
                    return Some(false);
                }
                if !expected.remove(&name) {
                    if set_aside && meta.is_dir() && prefix == "assets" && name["assets/".len()..].starts_with(PREV_PREFIX) {
                        continue;
                    }
                    if !cook_output(&name, meta.is_dir()) {
                        return Some(false);
                    }
                } else if meta.is_dir() {
                    if matches!(self.entries.get(&name), Some(Some(_))) {
                        return Some(false);
                    }
                } else if !meta.is_file() || !meta.permissions().readonly() {
                    return Some(false);
                } else if let Some(Some((sha, size))) = self.entries.get(&name)
                    && *size == meta.len()
                {
                    to_hash.push((path.clone(), sha.as_str(), Some(*size), *size));
                } else {
                    return Some(false);
                }
                if meta.is_dir() {
                    pending.push((path, name));
                }
            }
        }
        if !expected.is_empty() {
            return Some(false);
        }
        fast_read::verify_files_sha256(&to_hash, workers, stop)
    }

    /// Unpacks the package at `package` into `root` as Kiln.Host does, unless `root` holds it already ([`complete`]:
    /// a cook's files there are kept then, and what an earlier cook set aside: the cook that comes next puts it back or
    /// clears it). A damaged folder is replaced whole, by a complete one made beside it, but never while a running game
    /// has it open ([`in_use`]: `GameRunning`, nothing moved).
    #[cfg(feature = "zip")]
    pub fn unpack(&self, package: &Path, root: &Path) -> Result<()> {
        self.unpack_until(package, root, fast_read::play_workers(), &|| false)
    }

    #[cfg(feature = "zip")]
    pub(crate) fn unpack_until(&self, package: &Path, root: &Path, workers: usize, stop: &dyn Fn() -> bool) -> Result<()> {
        match self.holds_until(root, true, workers, stop) {
            Some(true) => return Ok(()),
            Some(false) => {}
            None => return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln.")),
        }
        // asked before the work, and again right before the folder moves
        let not_in_use = || -> Result<()> {
            if std::fs::symlink_metadata(root).is_ok() && in_use(root) {
                return Err(Error::new(ErrorCode::GameRunning, format!("{}: a running game has this mod package's files open. Close the game first", root.display())));
            }
            Ok(())
        };
        not_in_use()?;
        let expanded = self.entries.values().flatten().map(|(_, size)| *size).sum();
        let parent = root.parent().ok_or_else(|| Error::invalid("no package folder"))?;
        if std::fs::symlink_metadata(parent).is_ok_and(|m| m.file_type().is_symlink() || crate::hash::is_reparse_point(&m)) {
            return Err(Error::new(ErrorCode::Refused, format!("{}: the package folder is a link", parent.display())));
        }
        let staging = crate::library::TempDir::scratch_checked(parent, "kiln-expand", || {
            crate::mod_size::room(root, 0, expanded, self.cookable() && !self.ships_cooked(), self.entries.len() as u64)
        })?;
        // Header/structure checks without unpacking, then one pass that writes and hashes every entry.
        let zip = inspect_archive(package, InspectMode::HeadersOnly, workers, stop, None)?.zip;
        let zip_len = zip.len();
        if zip_len != self.entries.len() {
            return Err(Error::new(ErrorCode::HashMismatch, format!("{}: the package changed while it was unpacked", package.display())));
        }
        let mut file_jobs: Vec<(usize, std::path::PathBuf, u64, &str)> = Vec::new();
        let mut total_bytes = 0u64;
        for i in 0..zip_len {
            if stop() {
                return Err(Error::new(ErrorCode::Canceled, "Canceled while unpacking the .kiln."));
            }
            let entry = zip.by_index_data(i).map_err(zip_error)?;
            let name = entry.name().map_err(zip_error)?.into_owned();
            let path = staging.path().join(name.trim_end_matches('/'));
            std::fs::create_dir_all(if entry.is_dir() { &path } else { path.parent().unwrap_or(staging.path()) })?;
            if entry.is_dir() {
                if self.entries.get(&name) != Some(&None) || entry.size() != 0 {
                    return Err(Error::new(ErrorCode::HashMismatch, format!("{}: the package changed while it was unpacked", package.display())));
                }
                continue;
            }
            let Some(Some((sha, expected_size))) = self.entries.get(&name) else {
                return Err(Error::new(ErrorCode::HashMismatch, format!("{}: the package changed while it was unpacked", package.display())));
            };
            let declared = entry.size();
            if declared != *expected_size {
                return Err(Error::new(ErrorCode::HashMismatch, format!("{}: the package changed while it was unpacked", package.display())));
            }
            total_bytes = total_bytes.saturating_add(declared);
            file_jobs.push((i, path, declared, sha.as_str()));
        }
        fast_read::run_indexed_with(
            file_jobs.len(),
            total_bytes,
            fast_read::PARALLEL_MIN_ENTRIES,
            workers,
            stop,
            || zip.clone(),
            |j, z, _, buf, check| {
                let (idx, path, declared, want_sha) = &file_jobs[j];
                let mut entry = z.by_index(*idx).map_err(zip_error)?;
                #[cfg(test)]
                fast_read::counters::inc_zip_entry_inflated();
                let mut file = std::fs::File::create_new(path).map_err(crate::util::io_at(path, "creating"))?;
                let (got_sha, _) = copy_hashed_until(&mut entry, &mut file, *declared, buf, check)?;
                if got_sha != *want_sha {
                    return Err(Error::new(ErrorCode::HashMismatch, format!("{}: the package changed while it was unpacked", package.display())));
                }
                let mut perms = file.metadata()?.permissions();
                perms.set_readonly(true);
                file.set_permissions(perms)?;
                Ok(())
            },
        )?;
        // what is there (damaged, or a link: moved as a link, never followed) goes once the new folder is in its place
        not_in_use()?;
        install_unpacked_tree(staging.path(), root)
    }
    #[cfg(not(feature = "zip"))]
    pub fn unpack(&self, _: &Path, _: &Path) -> Result<()> { Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support")) }
    #[cfg(all(not(feature = "zip"), feature = "cooktools"))]
    pub(crate) fn unpack_until(&self, _: &Path, _: &Path, _: usize, _: &dyn Fn() -> bool) -> Result<()> {
        Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support"))
    }
}

// The existing cache can include cooked files. Never discard it on a failed second rename.
// Keep a failed rollback separate from disposable staging so the next cleanup cannot erase it.
#[cfg(feature = "zip")]
fn install_unpacked_tree(staged: &Path, root: &Path) -> Result<()> {
    let create = crate::util::io_at(root, "creating");
    match std::fs::symlink_metadata(root) {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return std::fs::rename(staged, root).map_err(create),
        Err(e) => return Err(crate::util::io_at(root, "checking")(e)),
        Ok(_) => {}
    }
    let backup = crate::library::TempDir::create_new(crate::util::with_suffix(staged, ".old"))?;
    let damaged = backup.path().join("tree");
    std::fs::rename(root, &damaged).map_err(crate::util::io_at(root, "moving aside"))?;
    if let Err(e) = std::fs::rename(staged, root) {
        if let Err(restore) = std::fs::rename(&damaged, root) {
            backup.keep();
            return Err(crate::util::io_at(&damaged, "restoring")(restore));
        }
        return Err(create(e));
    }
    let _ = crate::util::make_tree_writable(&damaged);
    Ok(())
}

/// Prepare an internal Library folder, without unpacking executable code or content. The ordinary Library import
/// keeps its update, profile, rollback, icon and list behavior; profile rendering points the host at the package file.
#[cfg(feature = "zip")]
pub fn stage(path: &Path, parent: &Path) -> Result<crate::library::TempDir> {
    stage_with(path, parent, &mut crate::task::NoProgress, None)
}

/// A batch can reserve its copies together. Only use that budget for the file size it covered.
#[cfg(feature = "zip")]
pub(crate) fn copy_room(dest: &Path, size: u64, reserved: Option<u64>) -> Result<()> {
    match reserved {
        Some(bytes) if bytes == size => Ok(()),
        Some(_) => Err(Error::new(ErrorCode::HashMismatch, "Package size changed before copying.")),
        None => crate::mod_size::room(dest, size, 0, false, 1),
    }
}

#[cfg(feature = "zip")]
pub(crate) fn stage_with(path: &Path, parent: &Path, progress: &mut dyn crate::task::Progress,
                         reserved: Option<u64>) -> Result<crate::library::TempDir> {
    let input = std::fs::File::open(path)?;
    let size = input.metadata()?.len();
    crate::mod_size::file_size(size)?;
    let tmp = crate::library::TempDir::scratch_checked(parent, "kiln-mod-package", || copy_room(parent, size, reserved))?;
    let snapshot = tmp.path().join(".package");
    crate::task::stream(input, std::fs::File::create_new(&snapshot)?, size, progress, "Copying mod")?;
    let inspected = inspect_progress(&snapshot, InspectMode::VerifyOnly { capture_manifest: true }, &|| false, progress)?;
    let mut zip = inspected.zip;
    let bytes = inspected.manifest.ok_or_else(|| Error::invalid(".kiln has no kiln.mod.json"))?;
    let parsed = crate::manifest::parse_kiln(&crate::manifest::decode_text(&bytes))?;
    std::io::Write::write_all(&mut std::fs::File::create_new(tmp.path().join(crate::manifest::KILN_MANIFEST))?, &bytes)?;
    library_inventory(&parsed, &mut zip)?;
    let file = filename(&parsed.id);
    crate::bundle::safe_rel_path(&file)?;
    if crate::modpack::pack::windows_device(&file) { return Err(Error::invalid("package id is a reserved file name")); }
    // launcher-icon.png stays in the package (mod_icons::read_package): a mirror would change the wrapper's hash, which
    // every launcher version must stage the same (wrapper_content_hash).
    for name in parsed.icon.as_deref().into_iter().filter(|n| *n != crate::mod_icons::CONVENTION).chain(Some(crate::mod_icons::CONVENTION)) {
        if let Ok(mut entry) = zip.by_name(name) {
            if entry.size() > crate::mod_icons::MAX_BYTES || entry.is_dir() { continue; }
            let target = tmp.path().join(name);
            std::fs::create_dir_all(target.parent().unwrap())?;
            mirror(&mut entry, &target)?;
        }
    }
    drop(zip);
    std::fs::rename(snapshot, tmp.path().join(file))?;
    Ok(tmp)
}
#[cfg(feature = "zip")]
fn mirror<R: std::io::Read>(entry: &mut zip::read::ZipFile<'_, R>, target: &Path) -> Result<()> {
    use std::io::Read;
    let size = entry.size();
    let mut out = std::fs::File::create_new(target)?;
    if std::io::copy(&mut entry.take(size.saturating_add(1)), &mut out)? != size {
        return Err(Error::invalid(".kiln metadata length mismatch"));
    }
    Ok(())
}
#[cfg(not(feature = "zip"))]
pub fn stage(_: &Path, _: &Path) -> Result<crate::library::TempDir> {
    Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support"))
}

/// Import a single immutable mod package. Library updates select another package atomically through the profile;
/// neither that selection nor replacing its game-side copy touches config/ or data/.
pub(crate) fn import(dirs: &crate::paths::DataDirs, path: &Path, source: &crate::library::ImportSource,
    report: &mut crate::library::ImportReport, progress: &mut dyn crate::task::Progress, reserved: Option<u64>) -> Result<()> {
    #[cfg(feature = "zip")]
    let tmp = stage_with(path, &dirs.library(), progress, reserved)?;
    #[cfg(not(feature = "zip"))]
    let _ = reserved;
    #[cfg(not(feature = "zip"))]
    let tmp = stage(path, &dirs.library())?;
    let (rec, sha256) = staged_record_with(tmp.path(), source, progress)?;
    let before = report.order.len();
    let mut finder = crate::proc::Finder::default();
    crate::library::commit_progress(dirs, tmp.path(), rec, report, &mut |dir, exe| finder.find(dir, exe), progress)?;
    // Update checks: bind every imported/re-imported package to its .kiln SHA-256 (an enclosing release
    // .zip imported via library::import_inner overwrites this with the outer archive's digest).
    // Modpack installs (`import_exact`) do not write per-mod release receipts, matching folder imports.
    if !crate::library::importing_exact() && let Some(sha256) = sha256 {
        let refs = &report.order[before..];
        let _ = crate::updates::receipt::capture_archive(dirs, refs, &sha256);
    }
    Ok(())
}

/// Use the same immutable wrapper and import identity for direct imports and a reviewed local selection.
pub(crate) fn staged_record(folder: &Path, source: &crate::library::ImportSource) -> Result<crate::library::ImportRecord> {
    Ok(staged_record_with(folder, source, &mut crate::task::NoProgress)?.0)
}

fn staged_record_with(folder: &Path, source: &crate::library::ImportSource, progress: &mut dyn crate::task::Progress)
    -> Result<(crate::library::ImportRecord, Option<String>)> {
    let m = crate::manifest::read_kiln(folder)?;
    let file = filename(&m.id);
    let pkg = folder.join(&file);
    #[cfg(feature = "zip")]
    let content_hash = logical_hash_with(&pkg, progress)?;
    #[cfg(not(feature = "zip"))]
    let content_hash = logical_hash(&pkg)?;
    let records = crate::hash::records_with(folder, true, progress)?;
    let sha256 = records.iter().find(|r| r.path == file).map(|r| r.sha256.clone());
    Ok((crate::library::ImportRecord {
        content_hash: Some(content_hash),
        format: 1, kind: crate::manifest::ModKind::Kiln, id: m.id, name: Some(m.name), version: m.version,
        hash: crate::hash::mod_identity_records(records)?, imported: crate::util::now_rfc3339(), source: Some(source.clone()),
        size: std::fs::metadata(&pkg)?.len(), side: Some(m.side), clients: Some(m.clients),
        file: Some(file), manifest_id: None, game_folder: None, loader_part: None, addon_for: None,
    }, sha256))
}

/// Only a canonical wrapper may pair a storage hash with the ZIP's logical identity. In particular the
/// mirrored manifest/icons must describe this snapshot, not an earlier version replaced in place.
pub(crate) fn wrapper_content_hash(folder: &Path, file: &str, storage_hash: &str) -> Result<String> {
    wrapper_content_hash_in(folder, file, storage_hash, folder.parent().unwrap())
}

/// [`wrapper_content_hash`], staging in `scratch` (a folder of its own is made there and removed again).
fn wrapper_content_hash_in(folder: &Path, file: &str, storage_hash: &str, scratch: &Path) -> Result<String> {
    let staged = stage(&folder.join(file), scratch)?;
    if crate::hash::mod_identity(staged.path())? != storage_hash {
        return Err(Error::new(ErrorCode::HashMismatch, format!("{file}: Library metadata does not match the package. Import the .kiln file again.")));
    }
    logical_hash(&staged.path().join(file))
}

/// What a Library folder whose import record names no file holds. Launchers before 0.2.0-dev.32.23 did not know `.kiln`:
/// a Crucible pack's packaged mod (kiln.mod.json, its icons and `<id>.kiln`) went into their Library as a folder mod,
/// with a record that names no file, and a later launcher that finds the entry by its hash would point the game at that
/// folder (KR-T6WX: Kiln.Host then looks for the mod's DLL beside the package). Nothing is guessed: such a folder is the
/// package only when it is exactly what staging its one `<id>.kiln` makes today ([`wrapper_content_hash`]) and still
/// what its record names. A folder mod may carry an opaque file of that name, so anything else is [`Unnamed::Unclear`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum Unnamed {
    /// No `.kiln` file in it: a folder mod, or an entry of another kind.
    Folder,
    /// The package (`<id>.kiln`) and its logical identity (the record's `contentHash`).
    Package { file: String, content_hash: String },
    /// Kiln cannot tell, in words: the record is left as it is.
    Unclear(String),
}

/// [`Unnamed`] of the entry at `folder` with the record `rec` (which names no file).
pub(crate) fn unnamed(folder: &Path, rec: &crate::library::ImportRecord) -> Unnamed {
    use crate::manifest::ModKind;
    let list = match std::fs::read_dir(folder) {
        Ok(list) => list,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return if rec.kind == ModKind::Kiln {
            Unnamed::Unclear("its Library folder is missing".into())
        } else { Unnamed::Folder },
        Err(e) => return Unnamed::Unclear(format!("its Library folder cannot be read ({e})")),
    };
    let mut packages: Vec<String> = list.flatten()
        .filter(|e| e.file_type().is_ok_and(|t| t.is_file()) && is_package(&e.path()))
        .map(|e| e.file_name().to_string_lossy().into_owned()).collect();
    packages.sort();
    if packages.is_empty() {
        return Unnamed::Folder;
    }
    if rec.kind != ModKind::Kiln {
        return Unnamed::Unclear(format!("a {} entry with {}: only Kiln mods come as .kiln packages", rec.kind.as_str(), packages.join(", ")));
    }
    let file = filename(&rec.id);
    if packages != [file.clone()] {
        return Unnamed::Unclear(format!("it holds {} where a package of {} is {file} alone", packages.join(", "), rec.id));
    }
    if !folder.join(crate::manifest::KILN_MANIFEST).is_file() {
        return Unnamed::Unclear(format!("it holds {file} without the kiln.mod.json beside it"));
    }
    if let Some(dll) = first_dll(folder) {
        return Unnamed::Unclear(format!("it holds {file} and a DLL of its own ({dll}): a folder mod or a package, Kiln cannot tell"));
    }
    match crate::hash::mod_identity(folder) {
        Ok(h) if h == rec.hash => {}
        Ok(_) => return Unnamed::Unclear("its files changed since it was imported".into()),
        Err(e) => return Unnamed::Unclear(format!("its files cannot be read ({})", e.message)),
    }
    // Staged in the system's temporary folder, not beside the entry: a read writes nothing into the Library, and a
    // read-only Library is checked too. Only when that folder cannot be used is the Library's own one tried.
    let checked = wrapper_content_hash_in(folder, &file, &rec.hash, &std::env::temp_dir())
        .or_else(|e| if unreadable(&e) { wrapper_content_hash(folder, &file, &rec.hash) } else { Err(e) });
    match checked {
        Ok(content_hash) => Unnamed::Package { file, content_hash },
        Err(e) if unreadable(&e) => Unnamed::Unclear(format!("{file} could not be checked ({})", e.message)),
        Err(e) => Unnamed::Unclear(format!("{file} is not the package its Library folder was made from ({})", e.message)),
    }
}

/// An error that says nothing about the package itself (a folder that cannot be written or read).
fn unreadable(e: &Error) -> bool {
    matches!(e.code, ErrorCode::Io | ErrorCode::Permission | ErrorCode::NotFound | ErrorCode::AlreadyExists | ErrorCode::Timeout)
}

/// Whether the Kiln entry at `folder` (its record names no package) cannot be put into a profile as a folder: it holds
/// `<id>.kiln` and no DLL of its own, and as a folder it would not run. Its kiln.mod.json names an assembly the folder
/// does not hold (or cannot be read): Kiln.Host would look for that DLL beside the package. Or it is a data mod's
/// package: the package reads as one of the mod `id`, and the folder holds nothing but what a package's Library folder
/// mirrors (kiln.mod.json, its icons and the package). A folder mod that carries a file of that name beside files of its
/// own (opaque data, a data mod's build output) runs as a folder, as before ([`crate::library::profile_payload`]).
pub(crate) fn package_only(folder: &Path, id: &str) -> bool {
    let file = filename(id);
    let Some(files) = files_under(folder) else { return false };
    if !folder.join(&file).is_file() || files.iter().any(|f| dll(f)) {
        return false;
    }
    let Ok(m) = crate::manifest::read_kiln(folder) else { return true };
    if !m.entry_assembly.is_empty() {
        return !folder.join(&m.entry_assembly).is_file();
    }
    let mirrored = [crate::manifest::KILN_MANIFEST, crate::mod_icons::CONVENTION, file.as_str()];
    files.iter().all(|f| mirrored.contains(&f.as_str()) || m.icon.as_deref() == Some(f.as_str()))
        && manifest(&folder.join(&file)).is_ok_and(|p| p.id == id)
}

fn dll(rel: &str) -> bool {
    rel.to_ascii_lowercase().ends_with(".dll")
}

/// The first `.dll` file under `folder` (relative, `/`-separated), links not followed. Library folders are small; past
/// 4096 entries it says there is one: never call a big folder code-free.
fn first_dll(folder: &Path) -> Option<String> {
    match files_under(folder) {
        Some(files) => files.into_iter().find(|f| dll(f)),
        None => Some("...".into()),
    }
}

/// Every file under `folder` (relative, `/`-separated), links not followed; None past 4096 entries.
fn files_under(folder: &Path) -> Option<Vec<String>> {
    let mut pending = vec![(folder.to_path_buf(), String::new())];
    let (mut seen, mut out) = (0usize, Vec::new());
    while let Some((dir, prefix)) = pending.pop() {
        for e in std::fs::read_dir(&dir).into_iter().flatten().flatten() {
            seen += 1;
            if seen > 4096 {
                return None;
            }
            let name = e.file_name().to_string_lossy().into_owned();
            let rel = if prefix.is_empty() { name } else { format!("{prefix}/{name}") };
            match e.file_type() {
                Ok(t) if t.is_dir() => pending.push((e.path(), rel)),
                Ok(t) if t.is_file() => out.push(rel),
                _ => {}
            }
        }
    }
    Some(out)
}

/// A verified modpack explicitly marks Library wrappers with their logical identity. Never infer package
/// installation from a folder mod's payload names: it may legitimately carry an opaque <id>.kiln file.
pub(crate) fn pack_import_path(kind: crate::manifest::ModKind, id: &str, folder: &Path,
    content_hash: Option<&str>) -> Result<std::path::PathBuf> {
    let Some(expected) = content_hash.filter(|_| kind == crate::manifest::ModKind::Kiln) else { return Ok(folder.to_path_buf()) };
    let file = filename(id);
    if wrapper_content_hash(folder, &file, &crate::hash::mod_identity(folder)?)? != expected {
        return Err(Error::new(ErrorCode::HashMismatch, format!("{id}: package logical identity differs from the modpack")));
    }
    Ok(folder.join(file))
}

/// The Mods page keeps both rows and explains why a development folder takes precedence over a package of its id.
pub(crate) fn mark_folder_conflicts(game: &Path, mods: &mut [crate::found::FoundMod]) {
    let folders: std::collections::HashSet<_> = mods.iter()
        .filter(|m| m.kind == Some(crate::manifest::ModKind::Kiln) && Path::new(&m.path).parent() == Some(Path::new("kiln/mods")) && game.join(&m.path).is_dir())
        .filter_map(|m| m.id.clone()).collect();
    for m in mods.iter_mut().filter(|m| Path::new(&m.path).parent() == Some(Path::new("kiln/mods")) && is_package(Path::new(&m.path)) && game.join(&m.path).is_file()) {
        if m.id.as_ref().is_some_and(|id| folders.contains(id)) {
            m.state = crate::found::FoundState::Off;
            m.via = None;
            m.fix = None;
            m.reason = "package-folder-conflict".into(); // localized by the launcher, not a runtime refusal
        }
    }
}

/// Keep `kiln publish --project` working with KilnPack's one-package release zip. Audit the package's contents with
/// the existing publishing policy too: wrapping files must not hide secrets or game-derived output from that audit.
#[cfg(feature = "zip")]
pub(crate) fn audit_release<R: std::io::Read + std::io::Seek>(zip: &mut zip::ZipArchive<R>,
    input: &crate::publish::artifact::AuditInput<'_>) -> Result<crate::publish::artifact::AuditReport> {
    use std::io::Read;
    use crate::publish::{artifact, policy};
    let temp = crate::library::TempDir::scratch(&std::env::temp_dir(), "kiln-release-audit")?;
    let package = temp.path().join("audit.kiln");
    let mut member = zip.by_index(0).map_err(zip_error)?;
    let declared = member.size();
    if declared > policy::MAX_ZIP_BYTES { return Err(policy::Refusal::new("too-large", None, policy::ASSET_LIMIT).into()); }
    // The package, its staged copy and the normalized archive coexist during the audit.
    crate::mod_size::room(temp.path(), declared.saturating_mul(3), 0, false, 3)?;
    let size = std::io::copy(&mut member.by_ref().take(declared.saturating_add(1)), &mut std::fs::File::create(&package)?)?;
    if size != declared { return Err(Error::invalid(".kiln release member size mismatch")); }
    let _mod = stage(&package, temp.path())?; // requires the managed kiln.mod.json too: no native .kiln packages
    let normalized = temp.path().join("audit.zip");
    if !artifact::normalize_root(&package, &normalized)? { return Err(Error::invalid(".kiln needs kiln.mod.json at its root")); }
    artifact::audit(&normalized, input)
}

#[cfg(all(test, feature = "zip"))]
#[path = "mod_package_large_tests.rs"]
mod large_tests;

#[cfg(all(test, feature = "zip"))]
mod reader_tests {
    use super::*;

    #[test]
    fn a_failed_unpack_move_restores_the_previous_cache() {
        let temp = crate::library::TempDir::new(&std::env::temp_dir(), "km-unpack-swap").unwrap();
        let root = temp.path().join("previous");
        std::fs::create_dir(&root).unwrap();
        std::fs::write(root.join("data"), "previous").unwrap();
        assert!(install_unpacked_tree(&temp.path().join("missing"), &root).is_err());
        assert_eq!(std::fs::read(root.join("data")).unwrap(), b"previous");
        assert_eq!(std::fs::read_dir(temp.path()).unwrap().count(), 1);
    }

    #[test]
    fn the_stamp_includes_the_end_of_a_large_directory() {
        use std::io::{Seek, Write};
        let temp = crate::library::TempDir::new(&std::env::temp_dir(), "km-stamp").unwrap();
        let mut file = std::fs::File::create_new(temp.path().join("directory")).unwrap();
        file.set_len(3 + (64 << 20)).unwrap();
        let before = hash_directory(&mut file, 3).unwrap();
        file.seek(std::io::SeekFrom::End(0)).unwrap();
        file.write_all(b"!").unwrap();
        assert_ne!(before, hash_directory(&mut file, 3).unwrap());
    }

    #[test]
    fn ten_gib_entry_uses_worker_buffers_and_counts_past_four_gib() {
        struct Generated(u64);
        impl std::io::Read for Generated {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                assert!(buf.len() <= fast_read::PIECE_BYTES);
                // No digest or output in this test, so only count what would fit.
                let n = self.0.min(buf.len() as u64);
                self.0 -= n;
                Ok(n as usize)
            }
        }
        let size = (10u64 << 30) + 17;
        let bytes = AtomicU64::new(0);
        fast_read::run_indexed(16, size + 15, 1, 16, &|| false, |i, _, buf, check| {
            let declared = if i == 0 { size } else { 1 };
            let (n, _) = stream_entry_until(&mut Generated(declared), declared, buf, false, None, None, Some(&bytes), check)?;
            assert_eq!(n, declared);
            Ok(())
        }).unwrap();
        assert_eq!(bytes.into_inner(), size + 15);
    }

    fn pack(at: &Path, files: &[(&str, &[u8])]) {
        use std::io::Write;
        let mut z = zip::ZipWriter::new(std::fs::File::create(at).unwrap());
        for (name, data) in files {
            z.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
            z.write_all(data).unwrap();
        }
        z.finish().unwrap();
    }

    #[test]
    fn staging_uses_the_batch_reservation_only_for_the_original_size() {
        let parent = Path::new(".");
        crate::fetch::with_free_space_for_tests(Some(0), || {
            copy_room(parent, 1000, Some(1000)).unwrap();
            assert_eq!(copy_room(parent, 1001, Some(1000)).unwrap_err().code, ErrorCode::HashMismatch);
            assert!(crate::quick::is_disk_space_error(&copy_room(parent, 1000, None).unwrap_err()));
        });
    }

    #[test]
    fn mixed_import_keeps_the_good_items_before_and_after_a_full_drive_refusal() {
        use crate::{library, paths::DataDirs, fetch::with_free_space_for_tests, task::NoProgress};
        let t = library::TempDir::new(&std::env::temp_dir(), "km-space-batch").unwrap();
        let dirs = DataDirs::at(t.path().join("data"));
        let package = |id: &str, n: usize| {
            let path = t.path().join(format!("{id}.kiln"));
            let manifest = format!(r#"{{"id":"{id}","name":"{id}","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll"}}"#);
            let bytes: Vec<u8> = (0..n).map(|i| (i as u32).wrapping_mul(2654435761).rotate_left(i as u32 % 31) as u8).collect();
            pack(&path, &[("kiln.mod.json", manifest.as_bytes()), ("M.dll", &bytes)]);
            path
        };
        let first = package("small-a", 1);
        let last = package("small-b", 1);
        let big = package("too-big", 1 << 20);
        let zip = t.path().join("too-big.zip");
        pack(&zip, &[("too-big.kiln", &std::fs::read(&big).unwrap())]);
        let free = crate::data_folder::needed_bytes(std::fs::metadata(&big).unwrap().len() / 2, 1, 4096);
        let one = with_free_space_for_tests(Some(free), || library::import(&dirs, std::slice::from_ref(&big), &mut NoProgress)).unwrap_err();
        assert!(crate::quick::is_disk_space_error(&one));
        let report = with_free_space_for_tests(Some(free), || library::import(&dirs, &[first, big, zip, last], &mut NoProgress)).unwrap();
        assert_eq!(report.imported.iter().map(|r| r.id.as_str()).collect::<Vec<_>>(), ["small-a", "small-b"]);
        assert_eq!(report.skipped.len(), 2);
        assert!(report.skipped.iter().all(|s| s.reason.contains("free disk space")));
        assert!(std::fs::read_dir(dirs.library()).unwrap().flatten().all(|e| !e.file_name().to_string_lossy().starts_with('.')));
    }

    #[test]
    fn mixed_import_canceled_at_item_start_does_not_publish_it() {
        use crate::{library, paths::DataDirs, task::Progress};
        struct Cancel(bool);
        impl Progress for Cancel {
            fn report(&mut self, _: Option<f32>, s: &str) { self.0 |= s.starts_with("importing "); }
            fn canceled(&self) -> bool { self.0 }
        }
        let t = library::TempDir::new(&std::env::temp_dir(), "km-space-cancel").unwrap();
        let dirs = DataDirs::at(t.path().join("data"));
        let zip = t.path().join("mod.zip");
        pack(&zip, &[("kiln.mod.json", br#"{"id":"canceled","name":"Canceled","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll"}"#), ("M.dll", b"x")]);
        assert_eq!(library::import(&dirs, &[zip], &mut Cancel(false)).unwrap_err().code, ErrorCode::Canceled);
        assert!(std::fs::read_dir(dirs.library()).unwrap().next().is_none());
    }

    /// An open file would keep an update, a removal or a cook of the mod waiting on Windows; a package replaced between two
    /// reads is not read with the old one's directory.
    #[test]
    fn a_reader_keeps_no_file_open_and_notices_a_replaced_package() {
        let dir = crate::library::TempDir::new(&std::env::temp_dir(), "km-pkg-reader").unwrap();
        let at = dir.path().join("a.kiln");
        pack(&at, &[("kiln.mod.json", b"{}"), ("content/Items.json", b"one"), ("big.bin", &[7; 4096])]);
        let mut r = Reader::open(&at, &|| false).unwrap();
        assert!(r.handle.borrow().file.is_none(), "closed after the checks");
        assert_eq!(r.read("content/items.JSON", 16).unwrap(), b"one", "upper and lower case count alike");
        assert!(r.handle.borrow().file.is_none(), "closed after a read");
        assert!(r.read("big.bin", 16).unwrap_err().message.contains("larger than"));
        assert!(r.read("none", 16).is_err());
        assert!(r.handle.borrow().file.is_none(), "closed after a failed read");
        assert_eq!(content_files(&at, &["json"], 8, 16).unwrap(), [("content/Items.json".to_string(), b"one".to_vec())]);
        assert!(content_files(&at, &["json"], 0, 16).is_err());
        pack(&at, &[("kiln.mod.json", b"{}"), ("content/Items.json", b"another one")]);
        assert!(r.read("content/Items.json", 16).unwrap_err().message.contains("changed while it was read"));
    }

    /// A package may inflate to a thousand times its size: what is read of it in all has an end.
    #[test]
    fn a_reader_stops_at_its_budget() {
        let dir = crate::library::TempDir::new(&std::env::temp_dir(), "km-pkg-budget").unwrap();
        let at = dir.path().join("a.kiln");
        pack(&at, &[("kiln.mod.json", b"{}"), ("a.bin", &[0; 1000])]);
        let mut r = Reader::open(&at, &|| false).unwrap();
        r.spent = Reader::MAX_READ - 1500;
        assert_eq!(r.read("a.bin", 4096).unwrap().len(), 1000);
        assert!(r.read("a.bin", 4096).unwrap_err().message.contains("at most 1024 MB"));
    }

    #[test]
    fn content_and_unpack_inflate_each_entry_once_on_one_and_eight_threads() {
        use std::io::Write;
        let dir = crate::library::TempDir::new(&std::env::temp_dir(), "km-pkg-once").unwrap();
        let at = dir.path().join("pkg.kiln");
        let manifest = br#"{"id":"once","name":"Once","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}"#;
        {
            let mut z = zip::ZipWriter::new(std::fs::File::create(&at).unwrap());
            let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
            let deflated = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
            z.add_directory("assets/", stored).unwrap();
            z.start_file("kiln.mod.json", deflated).unwrap();
            z.write_all(manifest).unwrap();
            z.start_file("Mod.dll", stored).unwrap();
            z.write_all(&vec![0x5a; 128 * 1024]).unwrap();
            for i in 0..8u8 {
                z.start_file(format!("assets/f{i:02}.bin"), deflated).unwrap();
                z.write_all(&vec![i.wrapping_add(1); 80 * 1024]).unwrap();
            }
            z.finish().unwrap();
        }
        let expected_logical = logical_hash(&at).unwrap();
        for workers in [1usize, 8] {
            fast_read::with_test_workers(workers, || {
                let (c, d) = fast_read::counters::measure(|| content(&at).unwrap());
                assert_eq!((d.zip_entries_inflated, d.zip_whole_hashes), (10, 1), "workers={workers}: {d:?}");
                assert_eq!(c.identity, expected_logical);
                let out = dir.path().join(format!("out-{workers}"));
                let (_, du) = fast_read::counters::measure(|| c.unpack(&at, &out).unwrap());
                assert_eq!(du.zip_entries_inflated, 10, "workers={workers}: {du:?}");
                assert!(c.complete(&out));
                #[cfg(feature = "cooktools")]
                {
                    let data = dir.path().join(format!("data-{workers}"));
                    let ((made, root), work) = fast_read::counters::measure(|| first_cook(&at, &data, &|| Ok(())).unwrap().unwrap());
                    assert_eq!((work.zip_entries_inflated, work.zip_whole_hashes), (10, 1));
                    assert_eq!(made.identity, expected_logical);
                    assert_eq!(root, c.folder(&data));
                    assert!(c.complete(&root));
                    assert!(first_cook(&at, &data, &|| Ok(())).unwrap().is_none());
                    crate::util::make_tree_writable(&data).unwrap();
                }
            });
        }
    }

    #[cfg(feature = "cooktools")]
    #[test]
    fn a_shipped_look_list_is_kept_but_does_not_change_mod_identity() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "km-looks").unwrap();
        let at = d.path().join("looks.kiln");
        let manifest = ("kiln.mod.json", br#"{"id":"demo","name":"Demo","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}"#.as_slice());
        let code = ("Mod.dll", b"code".as_slice());
        pack(&at, &[manifest, code]);
        let plain = content(&at).unwrap();
        assert!(!plain.ships_cooked());
        let list = ("assets/cooked/looks.v1.json", br#"{"format":1,"entries":[]}"#.as_slice());
        pack(&at, &[manifest, code, list]);
        let shipped = content(&at).unwrap();
        assert!(shipped.ships_cooked());
        assert_eq!(shipped.identity, plain.identity);
        let data = d.path().join("data");
        assert!(first_cook(&at, &data, &|| Ok(())).unwrap().is_none());
        let at_rest = d.path().join("unpacked");
        shipped.unpack(&at, &at_rest).unwrap();
        assert_eq!(std::fs::read(at_rest.join(list.0)).unwrap(), list.1);
        assert_eq!(crate::hash::mod_identity(&at_rest).unwrap(), plain.identity);
        crate::util::make_tree_writable(&at_rest).unwrap();
    }

    #[cfg(feature = "cooktools")]
    #[test]
    fn first_cook_never_publishes_a_changed_or_precooked_package() {
        let d = crate::library::TempDir::new(&std::env::temp_dir(), "km-first").unwrap();
        let at = d.path().join("mod.kiln");
        let data = d.path().join("data");
        let manifest = ("kiln.mod.json", br#"{"id":"demo","name":"Demo","version":"1.0.0","apiVersion":"0.2","entryAssembly":"Mod.dll"}"#.as_slice());
        pack(&at, &[manifest, ("assets/cooked/out", b"keep")]);
        assert!(first_cook(&at, &data, &|| Ok(())).unwrap().is_none());

        pack(&at, &[manifest, ("Mod.dll", b"code")]);
        let error = crate::fetch::with_free_space_for_tests(Some(0), || first_cook(&at, &data, &|| Ok(()))).unwrap_err();
        assert!(crate::quick::is_disk_space_error(&error));
        assert!(!data.exists());
        let second = std::cell::Cell::new(false);
        let result = first_cook(&at, &data, &|| {
            if second.replace(true) {
                let parent = data.join("demo").join(CONTENT);
                let stage = std::fs::read_dir(parent).unwrap().next().unwrap().unwrap();
                assert!(stage.file_name().to_string_lossy().starts_with(".tmp-"));
                pack(&at, &[manifest, ("Mod.dll", b"different code")]);
            }
            Ok(())
        });
        assert_eq!(result.unwrap_err().code, ErrorCode::HashMismatch);
        assert!(!data.exists());
        assert_eq!(std::fs::read_dir(d.path()).unwrap().count(), 1, "temporary files removed");
    }

    #[test]
    fn damaged_packages_give_same_error_on_one_and_eight_threads() {
        use std::io::Write;
        let dir = crate::library::TempDir::new(&std::env::temp_dir(), "km-pkg-err-threads").unwrap();
        let make = |name: &str, items: &[(&str, &[u8])], method: zip::CompressionMethod| {
            let p = dir.path().join(name);
            let mut z = zip::ZipWriter::new(std::fs::File::create(&p).unwrap());
            let opt = zip::write::SimpleFileOptions::default().compression_method(method);
            for (k, v) in items { z.start_file(*k, opt).unwrap(); z.write_all(v).unwrap(); }
            z.finish().unwrap();
            p
        };
        let manifest = br#"{"id":"err","name":"Err","version":"1.0.0","apiVersion":"0.2"}"#;
        let (a, b, c, d, e) = (vec![b'A'; 128 * 1024], vec![b'B'; 128 * 1024], vec![b'C'; 128 * 1024], vec![b'D'; 128 * 1024], vec![b'E'; 128 * 1024]);
        let items: &[(&str, &[u8])] = &[("kiln.mod.json", manifest), ("a.bin", &a), ("b.bin", &b), ("c.bin", &c), ("d.bin", &d), ("e.bin", &e)];
        let stored = zip::CompressionMethod::Stored;

        // Wrong CRC + bad later header, bad earlier header + later CRC, earlier CRC + later unsafe path,
        // wrong size, duplicate name, cut-off directory count, truncated end.
        let p_crc_hdr = make("crc_hdr.kiln", items, stored);
        let mut raw = std::fs::read(&p_crc_hdr).unwrap();
        let p = raw.windows(16).position(|w| w == [b'A'; 16]).unwrap(); raw[p] ^= 0xff;
        let h = raw.windows(5).position(|w| w == b"e.bin").unwrap(); raw[h..h + 5].copy_from_slice(b"x.bin");
        std::fs::write(&p_crc_hdr, &raw).unwrap();

        let p_hdr_crc = make("hdr_crc.kiln", items, stored);
        let mut raw = std::fs::read(&p_hdr_crc).unwrap();
        let h = raw.windows(5).position(|w| w == b"a.bin").unwrap(); raw[h..h + 5].copy_from_slice(b"z.bin");
        let p = raw.windows(16).position(|w| w == [b'E'; 16]).unwrap(); raw[p] ^= 0xff;
        std::fs::write(&p_hdr_crc, &raw).unwrap();

        let p_crc_unsafe = make("crc_unsafe.kiln", &[("kiln.mod.json", manifest), ("a.bin", &a), ("b.bin", &b), ("c.bin", &c), ("d.bin", &d), ("../escape.bin", &e)], stored);
        let mut raw = std::fs::read(&p_crc_unsafe).unwrap();
        let p = raw.windows(16).position(|w| w == [b'A'; 16]).unwrap(); raw[p] ^= 0xff;
        std::fs::write(&p_crc_unsafe, &raw).unwrap();

        let p_size = make("bad_size.kiln", &[("kiln.mod.json", manifest), ("a.bin", &a), ("b.bin", &b), ("c.bin", &c), ("d.bin", &d)], zip::CompressionMethod::Deflated);
        let mut raw = std::fs::read(&p_size).unwrap();
        let want = (a.len() as u32).to_le_bytes();
        let lo = raw.windows(5).position(|w| w == b"b.bin").unwrap() - 30;
        let cd = raw.windows(5).rposition(|w| w == b"b.bin").unwrap() - 46;
        assert_eq!((&raw[lo + 22..lo + 26], &raw[cd + 24..cd + 28]), (&want[..], &want[..]));
        raw[lo + 22..lo + 26].copy_from_slice(&100u32.to_le_bytes());
        raw[cd + 24..cd + 28].copy_from_slice(&100u32.to_le_bytes());
        std::fs::write(&p_size, &raw).unwrap();

        let p_dup = make("dup.kiln", &[("kiln.mod.json", manifest), ("a.bin", &a), ("b.bin", &b), ("c.bin", &c), ("A.bin", &d)], stored);
        let p_end = make("end.kiln", items, stored);
        let mut raw = std::fs::read(&p_end).unwrap();
        let eocd = raw.windows(4).rposition(|w| w == b"PK\x05\x06").unwrap();
        raw[eocd + 8..eocd + 10].copy_from_slice(&2u16.to_le_bytes());
        raw[eocd + 10..eocd + 12].copy_from_slice(&2u16.to_le_bytes());
        std::fs::write(&p_end, &raw).unwrap();

        let p_trunc = make("trunc.kiln", items, stored);
        let mut raw = std::fs::read(&p_trunc).unwrap();
        raw.truncate(raw.len() - 40);
        std::fs::write(&p_trunc, &raw).unwrap();

        // Entries that lie over each other: where only the local header shows it (its extra field reaches into the next
        // entry), and where the directory does (two entries at the same place). The second is refused unread.
        let p_extra = make("extra.kiln", items, stored);
        let mut raw = std::fs::read(&p_extra).unwrap();
        let lo = raw.windows(5).position(|w| w == b"b.bin").unwrap() - 30;
        raw[lo + 28..lo + 30].copy_from_slice(&60u16.to_le_bytes());
        std::fs::write(&p_extra, &raw).unwrap();
        let p_over = make("over.kiln", items, stored);
        let mut raw = std::fs::read(&p_over).unwrap();
        let (b_at, c_at) = (raw.windows(5).rposition(|w| w == b"b.bin").unwrap() - 46, raw.windows(5).rposition(|w| w == b"c.bin").unwrap() - 46);
        let place: [u8; 4] = raw[b_at + 42..b_at + 46].try_into().unwrap();
        raw[c_at + 42..c_at + 46].copy_from_slice(&place);
        std::fs::write(&p_over, &raw).unwrap();
        for (path, inflated) in [(&p_extra, true), (&p_over, false)] {
            for workers in [1usize, 8] {
                let (e, n) = fast_read::with_test_workers(workers, || fast_read::counters::measure(|| content(path).unwrap_err()));
                assert_eq!((e.code, e.message.as_str()), (ErrorCode::InvalidArgument, "duplicate or overlapping .kiln entries"), "{path:?}, {workers}");
                assert_eq!(n.zip_entries_inflated > 0, inflated, "{path:?}, {workers}");
            }
        }

        for (label, path) in [
            ("crc_then_hdr", &p_crc_hdr), ("hdr_then_crc", &p_hdr_crc), ("crc_then_unsafe", &p_crc_unsafe),
            ("wrong_size", &p_size), ("duplicate", &p_dup), ("dir_end", &p_end), ("truncated", &p_trunc),
        ] {
            let e1 = fast_read::with_test_workers(1, || content(path).unwrap_err());
            let e8 = fast_read::with_test_workers(8, || content(path).unwrap_err());
            assert_eq!((e1.code, e1.message), (e8.code, e8.message), "{label}");
        }
    }

    fn big_package(p: &Path, entries: u8, method: zip::CompressionMethod) {
        use std::io::Write;
        let mut z = zip::ZipWriter::new(std::fs::File::create(p).unwrap());
        let opt = zip::write::SimpleFileOptions::default().compression_method(method);
        z.start_file("kiln.mod.json", opt).unwrap();
        z.write_all(br#"{"id":"big","name":"Big","version":"1.0.0","apiVersion":"0.2"}"#).unwrap();
        for i in 0..entries {
            let mut x = u64::from(i) + 1; // bytes that do not compress
            let data: Vec<u8> = (0..300 * 1024 + usize::from(i) * 777).map(|_| { x ^= x << 13; x ^= x >> 7; x ^= x << 17; x as u8 }).collect();
            z.start_file(format!("a/{i:02}.bin"), opt).unwrap();
            z.write_all(&data).unwrap();
        }
        z.finish().unwrap();
    }

    /// On a hard disk every place that is not the next one costs a movement of its arm. What was read before comes out of
    /// the system's cache, so only a read beyond all earlier ones counts, and that has to go on where the last one ended.
    #[test]
    fn many_threads_read_a_package_from_the_front_to_the_end_in_one_stream() {
        use std::sync::Arc;
        let dir = crate::library::TempDir::new(&std::env::temp_dir(), "km-pkg-stream").unwrap();
        let at = dir.path().join("big.kiln");
        for (method, workers) in [
            (zip::CompressionMethod::Stored, 8), (zip::CompressionMethod::Deflated, 8), (zip::CompressionMethod::Stored, 1), (zip::CompressionMethod::Deflated, 1),
        ] {
            big_package(&at, 40, method);
            let directory = zip::ZipArchive::new(std::fs::File::open(&at).unwrap()).unwrap().central_directory_start();
            for (what, read) in [("content", (&|| { content(&at).unwrap(); }) as &dyn Fn()), ("manifest", &|| { manifest(&at).unwrap(); })] {
                let bag = Arc::new(fast_read::counters::Bag::default());
                fast_read::with_test_workers(workers, || fast_read::counters::with_bag(Some(bag.clone()), read));
                let (mut front, mut jumps) = (0, Vec::new());
                let reads = bag.reads.lock().unwrap();
                for &(from, to) in reads.iter().filter(|(from, _)| *from < directory) { // the directory is read first, and kept
                    if to > front {
                        if from > front { jumps.push((front, from)); }
                        front = to;
                    }
                }
                assert!(front >= directory && reads.len() > 40, "{what}: {} reads to {front}", reads.len());
                assert_eq!(jumps, [], "{what}, {method:?}, {workers} threads");
            }
        }
    }

    /// A hard link made of the package while it is read (the data folder is moved, a backup runs) changes no byte of it.
    #[test]
    fn a_hard_link_made_of_the_package_meanwhile_is_no_change() {
        use std::sync::atomic::{AtomicUsize, Ordering};
        let dir = crate::library::TempDir::new(&std::env::temp_dir(), "km-pkg-link").unwrap();
        let at = dir.path().join("big.kiln");
        big_package(&at, 40, zip::CompressionMethod::Stored);
        let plain = content(&at).unwrap();
        for workers in [1usize, 4] {
            std::thread::sleep(std::time::Duration::from_millis(50)); // the clock of a file's change time goes in steps
            let link = dir.path().join(format!("link-{workers}"));
            let before = crate::filecache::FileKey::of(&at).unwrap();
            let calls = AtomicUsize::new(0);
            let stop = || {
                if calls.fetch_add(1, Ordering::Relaxed) == 2 { std::fs::hard_link(&at, &link).unwrap(); }
                false
            };
            #[cfg(feature = "cooktools")]
            {
                let (c, stamp) = content_stamped(&at, workers, &stop).unwrap();
                assert_eq!((c.sha256, c.identity), (plain.sha256.clone(), plain.identity.clone()), "workers={workers}");
                assert!(stamp.is_none(), "workers={workers}: what the cook gets without a new reading must be the very file that was read");
            }
            #[cfg(not(feature = "cooktools"))]
            assert_eq!(content_until(&at, workers, &stop).unwrap().sha256, plain.sha256, "workers={workers}");
            assert!(link.exists() && crate::filecache::FileKey::of(&at).unwrap() != before, "workers={workers}: the link moved the change time");
        }
    }

    #[test]
    fn stop_and_mid_read_replacement_are_noticed() {
        use std::io::Write;
        use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
        let dir = crate::library::TempDir::new(&std::env::temp_dir(), "km-pkg-stop-rep").unwrap();
        let make = |p: &Path, byte: u8| {
            let mut z = zip::ZipWriter::new(std::fs::File::create(p).unwrap());
            let stored = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
            z.start_file("kiln.mod.json", stored).unwrap();
            z.write_all(br#"{"id":"big","name":"Big","version":"1.0.0","apiVersion":"0.2"}"#).unwrap();
            let chunk = vec![byte; 512 * 1024];
            for i in 0..16u8 { z.start_file(format!("a/{i:02}.bin"), stored).unwrap(); z.write_all(&chunk).unwrap(); }
            z.finish().unwrap();
        };
        let at = dir.path().join("big.kiln");
        let alt = dir.path().join("alt.kiln");
        make(&at, 0x33);
        make(&alt, 0x77);

        let calls = AtomicUsize::new(0);
        assert_eq!(content_until(&at, 4, &|| calls.fetch_add(1, Ordering::Relaxed) >= 3).unwrap_err().code, ErrorCode::Canceled);

        // Replace / overwrite the package mid-read (while stop keeps returning false): must be refused.
        let replaced = AtomicBool::new(false);
        let calls = AtomicUsize::new(0);
        let err = content_until(&at, 4, &|| {
            if calls.fetch_add(1, Ordering::Relaxed) >= 2 && !replaced.swap(true, Ordering::SeqCst) {
                #[cfg(unix)]
                let _ = std::fs::rename(&alt, &at);
                #[cfg(not(unix))]
                if let Ok(mut f) = std::fs::OpenOptions::new().write(true).open(&at) {
                    use std::io::{Seek, SeekFrom};
                    let _ = f.seek(SeekFrom::Start(0));
                    let _ = f.write_all(b"XXXX");
                }
            }
            false
        }).unwrap_err();
        assert!(replaced.load(Ordering::SeqCst));
        #[cfg(unix)]
        assert_eq!(err.code, ErrorCode::HashMismatch);
        #[cfg(not(unix))]
        assert!(matches!(err.code, ErrorCode::HashMismatch | ErrorCode::Parse | ErrorCode::InvalidArgument | ErrorCode::Io));
        #[cfg(not(unix))]
        let _ = std::fs::copy(&alt, &at);

        let c = content(&at).unwrap();
        let out = dir.path().join("out");
        c.unpack(&at, &out).unwrap();
        assert_eq!(c.holds_until(&out, false, 4, &|| true), None);
        assert_eq!(crate::hash::mod_identity_until(&out, 4, &|| true).unwrap_err().code, ErrorCode::Canceled);
    }
}
