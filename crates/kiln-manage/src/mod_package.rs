//! Read-only .kiln mods, distinct from Crucible's .kilnpack modpacks. Library metadata lives beside the original
//! package, never inside it. Only the manifest and display icons are mirrored; code and baked content stay zipped.
use crate::{Error, ErrorCode, Result};
use std::path::Path;

pub const EXTENSION: &str = "kiln";
pub const MIME: &str = "application/vnd.kiln.mod+zip";
/// A profile path, direct deployment and a server copy all name the single package, never its metadata folder.
pub(crate) fn filename(id: &str) -> String { format!("{id}.kiln") }

pub(crate) fn payload(rec: &crate::library::ImportRecord) -> Option<&str> {
    rec.file.as_deref().filter(|name| rec.kind == crate::manifest::ModKind::Kiln && *name == filename(&rec.id))
}

/// Unpacking and an optional cook also need space when the game can read a package in place.
#[cfg(feature = "zip")]
pub(crate) fn game_space(path: &Path, copy: u64, progress: &mut dyn crate::task::Progress) -> Result<(u64, u64)> {
    let mut zip = zip::ZipArchive::new(std::fs::File::open(path)?).map_err(zip_error)?;
    let (mut unpacked, mut recipe, mut baked) = (0u64, false, false);
    for i in 0..zip.len() {
        if progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln.")); }
        let e = zip.by_index_raw(i).map_err(zip_error)?;
        let name = e.name().map_err(zip_error)?;
        unpacked = unpacked.saturating_add(e.size());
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
    #[cfg(feature = "zip")]
    {
        let (bytes, files) = game_space(&src.join(name), size, progress)?;
        crate::mod_size::room(dst, bytes, 0, false, files)?;
    }
    #[cfg(not(feature = "zip"))]
    crate::mod_size::room(dst, size, 0, false, 1)?;
    let tmp = crate::library::TempDir::new(dst.parent().unwrap(), "kiln-place")?;
    let staged = tmp.path().join("payload");
    crate::task::stream(std::fs::File::open(src.join(name))?, std::fs::File::create_new(&staged)?, size,
        progress, "Copying to the game")?;
    if crate::hash::sha256_file_with(&staged, progress)?.0 != hash { return Err(Error::new(ErrorCode::HashMismatch, "package changed while copying")); }
    crate::util::rename_replace(&staged, dst)?;
    Ok((hash, true))
}

pub fn is_package(path: &Path) -> bool {
    path.extension().is_some_and(|e| e.eq_ignore_ascii_case(EXTENSION))
}

#[cfg(feature = "zip")]
fn archive(path: &Path) -> Result<zip::ZipArchive<std::fs::File>> {
    archive_until(path, &|| false)
}

/// Reads exactly what an entry holds to its end (which checks its CRC) and counts it, asking `stop` between pieces: a
/// package whose entries inflate to far more than its own size (a hostile download) can be given up on. `limit` is the
/// declared size plus one byte, so a dishonest size shows without inflating an unbounded stream.
#[cfg(feature = "zip")]
fn drain_until(entry: &mut impl std::io::Read, limit: u64, stop: &dyn Fn() -> bool, progress: &mut dyn crate::task::Progress) -> Result<u64> {
    use std::io::Read;
    let mut buf = vec![0u8; 64 * 1024];
    let (mut total, mut since) = (0u64, 0u64);
    let mut reader = entry.take(limit);
    loop {
        let n = match reader.read(&mut buf) {
            Ok(0) => return Ok(total),
            Ok(n) => n as u64,
            Err(e) if e.kind() == std::io::ErrorKind::Interrupted => continue,
            Err(e) => return Err(e.into()),
        };
        total += n;
        since += n;
        if since >= 4 << 20 {
            since = 0;
            progress.report(None, &format!("Checking mod ({} MiB)", total >> 20));
            if stop() || progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln.")); }
        }
    }
}

/// [`archive`], asking `stop` before each entry and while it inflates ([`drain_until`]); a true answer ends it with
/// `ErrorCode::Canceled`. The checks are the same.
#[cfg(feature = "zip")]
fn archive_until(path: &Path, stop: &dyn Fn() -> bool) -> Result<zip::ZipArchive<std::fs::File>> {
    archive_checked(path, stop, true, &mut crate::task::NoProgress)
}

/// [`archive_until`]; without `inflate` every check but the ones that need an entry's bytes (its real size and CRC):
/// only for a caller that makes those for each entry it reads ([`Reader::read`]).
#[cfg(feature = "zip")]
fn archive_checked(path: &Path, stop: &dyn Fn() -> bool, inflate: bool, progress: &mut dyn crate::task::Progress) -> Result<zip::ZipArchive<std::fs::File>> {
    use std::io::{Read, Seek, SeekFrom};
    let mut headers = std::fs::File::open(path)?;
    let packed = headers.metadata()?.len();
    crate::mod_size::file_size(packed)?;
    let limit = crate::mod_size::expanded(packed);
    let mut zip = zip::ZipArchive::new(headers.try_clone()?).map_err(zip_error)?;
    if zip.has_duplicate_names() || zip.has_overlapping_entries().map_err(zip_error)? {
        return Err(Error::invalid("duplicate or overlapping .kiln entries"));
    }
    let mut names = std::collections::BTreeMap::new();
    let mut total = 0u64;
    let zip_len = zip.len();
    for i in 0..zip_len {
        if stop() || progress.canceled() { return Err(Error::new(ErrorCode::Canceled, "Canceled while checking the .kiln.")); }
        let mut entry = zip.by_index(i).map_err(zip_error)?; // encrypted / unsupported entries refuse here
        let name = entry.name().map_err(zip_error)?.into_owned();
        let rel = name.strip_suffix('/').unwrap_or(&name);
        crate::bundle::safe_rel_path(rel)?;
        if name.contains('\\') || rel.split('/').any(|p| p.is_empty() || p == "." || p == "..")
            || entry.is_symlink() || rel.split('/').any(crate::modpack::pack::windows_device)
            || names.insert(crate::modpack::pack::fold_name(rel), entry.is_dir()).is_some()
            || !matches!(entry.compression(), zip::CompressionMethod::Stored | zip::CompressionMethod::Deflated)
        {
            return Err(Error::invalid(format!("unsafe or duplicate .kiln entry: {name}")));
        }
        let declared = entry.size();
        total = total.checked_add(declared).ok_or_else(|| Error::invalid(".kiln declared size overflow"))?;
        crate::mod_size::file_size(declared)?;
        if total > limit { return Err(crate::mod_size::too_large(limit)); }
        if name == crate::manifest::KILN_MANIFEST && declared > 4 << 20 {
            return Err(Error::invalid("The mod manifest is larger than 4 MiB."));
        }
        // Reading through EOF checks the CRC. One extra byte detects dishonest sizes.
        if inflate && drain_until(&mut entry, declared.saturating_add(1), stop, progress)? != declared {
            return Err(Error::invalid(format!(".kiln entry size mismatch: {name}")));
        }

        // ZipArchive indexes central names and flags. A streaming reader sees the local ones instead. Check
        // after consuming the entry: the cloned handle shares its cursor, and by_index seeks for the next entry.
        headers.seek(SeekFrom::Start(entry.central_header_start() + 38))?;
        let mut attrs = [0; 4];
        headers.read_exact(&mut attrs)?;
        if u32::from_le_bytes(attrs) & 0x400 != 0 { return Err(Error::invalid(format!("reparse point in .kiln entry: {name}"))); }
        headers.seek(SeekFrom::Start(entry.header_start()))?;
        let mut local = [0; 30];
        headers.read_exact(&mut local)?;
        let word = |i| u16::from_le_bytes([local[i], local[i + 1]]);
        let dword = |i| u32::from_le_bytes(local[i..i + 4].try_into().unwrap());
        let mut raw = vec![0; word(26) as usize];
        headers.read_exact(&mut raw)?;
        let size_matches = |size: u32, expected: u64| size == u32::MAX || u64::from(size) == expected;
        if raw != entry.name_raw() || word(6) != entry.flags().as_u16() || word(6) & 0x41 != 0
            || !matches!((word(8), entry.compression()), (0, zip::CompressionMethod::Stored) | (8, zip::CompressionMethod::Deflated)) || (word(6) & 8 == 0 && (dword(14) != entry.crc32()
            || !size_matches(dword(18), entry.compressed_size()) || !size_matches(dword(22), declared))) {
            return Err(Error::invalid(format!("inconsistent local .kiln entry header: {name}")));
        }
        if i + 1 == zip_len {
            // ZipArchive stops at the declared entry count. The last indexed record must actually end the directory.
            headers.seek(SeekFrom::Start(entry.central_header_start() + 28))?;
            let mut lengths = [0; 6];
            headers.read_exact(&mut lengths)?;
            let variable: i64 = lengths.chunks_exact(2).map(|b| i64::from(u16::from_le_bytes([b[0], b[1]]))).sum();
            headers.seek(SeekFrom::Current(12 + variable))?;
            let mut end = [0; 4];
            headers.read_exact(&mut end)?;
            if &end != b"PK\x05\x06" && &end != b"PK\x06\x06" { return Err(Error::invalid(".kiln directory entry count mismatch")); }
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

#[cfg(feature = "zip")]
fn zip_error(e: zip::result::ZipError) -> Error { Error::new(ErrorCode::Parse, format!(".kiln: {e}")) }

/// Integrity check used before the import's legacy folder/zip policy limits. Packages have their own declared bounds.
#[cfg(feature = "zip")]
pub fn validate(path: &Path) -> Result<()> { archive(path).map(|_| ()) }
#[cfg(feature = "zip")]
pub(crate) fn validate_with(path: &Path, progress: &mut dyn crate::task::Progress) -> Result<()> {
    archive_checked(path, &|| false, true, progress).map(|_| ())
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
    let mut zip = archive_checked(path, stop, true, progress)?;
    let parsed = preview_zip_manifest(&mut zip)?;
    library_inventory(&parsed, &mut zip)?;
    Ok(parsed)
}

/// For the picker only. Publication and staging still check every entry and the declared inventory.
#[cfg(feature = "zip")]
pub(crate) fn preview_manifest(path: &Path, progress: &mut dyn crate::task::Progress) -> Result<crate::manifest::KilnManifest> {
    preview_zip_manifest(&mut archive_checked(path, &|| false, false, progress)?)
}

/// Read just a ZIP's root manifest for display. This does not establish that the mod can be installed.
#[cfg(feature = "zip")]
pub fn preview_zip_manifest(zip: &mut zip::ZipArchive<std::fs::File>) -> Result<crate::manifest::KilnManifest> {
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
fn library_inventory(m: &crate::manifest::KilnManifest, zip: &mut zip::ZipArchive<std::fs::File>) -> Result<()> {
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

/// (0.2.0-dev.32.25) The files of a package whose names `want` takes, read without extracting anything (what a mod
/// does to characters, server::effects).
#[cfg(feature = "zip")]
pub(crate) fn read_files(path: &Path, want: &dyn Fn(&str) -> bool) -> Result<Vec<(String, Vec<u8>)>> {
    use std::io::Read;
    let mut zip = archive(path)?;
    let mut out = Vec::new();
    let mut budget = crate::mod_size::INSPECT;
    for i in 0..zip.len() {
        let entry = zip.by_index(i).map_err(zip_error)?;
        let name = entry.name().map_err(zip_error)?.into_owned();
        if entry.is_dir() || !want(&name) { continue; }
        let size = entry.size();
        budget = budget.checked_sub(size).ok_or_else(|| Error::invalid("The files selected for inspection exceed 512 MiB."))?;
        let mut bytes = Vec::new();
        entry.take(size.saturating_add(1)).read_to_end(&mut bytes)?;
        if bytes.len() as u64 != size { return Err(Error::invalid(format!(".kiln entry size mismatch: {name}"))); }
        out.push((name, bytes));
    }
    Ok(out)
}
#[cfg(not(feature = "zip"))]
pub(crate) fn read_files(_: &Path, _: &dyn Fn(&str) -> bool) -> Result<Vec<(String, Vec<u8>)>> {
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
        drop(archive_checked(path, stop, false, &mut crate::task::NoProgress)?);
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
    use std::io::{Read, Seek, SeekFrom};
    let mut file = std::fs::File::open(path).ok()?;
    let at = zip::ZipArchive::new(file.try_clone().ok()?).ok()?.central_directory_start();
    file.seek(SeekFrom::Start(at)).ok()?;
    let mut directory = Vec::new();
    file.take(64 << 20).read_to_end(&mut directory).ok()?;
    Some(crate::hash::sha256_hex(&directory))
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
    let manifest = if path.is_dir() { std::fs::read(path.join(crate::manifest::KILN_MANIFEST)).ok()? } else { peek(path, 4 << 20)?.1? };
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
    let mut zip = archive_checked(path, &|| false, false, progress)?;
    let mut records = Vec::new();
    for i in 0..zip.len() {
        let mut entry = zip.by_index(i).map_err(zip_error)?;
        let path = entry.name().map_err(zip_error)?.into_owned();
        let size = entry.size();
        let (sha256, _) = copy_hashed(&mut entry, &mut std::io::sink(), size, progress)?;
        if !entry.is_dir() { records.push(crate::hash::Record { path, size, sha256 }); }
    }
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
fn copy_hashed(from: &mut impl std::io::Read, to: &mut impl std::io::Write, declared: u64,
    progress: &mut dyn crate::task::Progress) -> Result<(String, u64)> {
    use sha2::{Digest, Sha256};
    let (mut digest, mut size, mut buf) = (Sha256::new(), 0u64, vec![0u8; 65536]);
    loop {
        let n = from.read(&mut buf)?;
        if n == 0 && size == declared { return Ok((crate::hash::hex(&digest.finalize()), size)); }
        if n == 0 || n as u64 > declared - size { return Err(Error::invalid(".kiln entry size mismatch")); }
        crate::task::bytes(progress, "Checking mod", size + n as u64, n)?;
        digest.update(&buf[..n]);
        to.write_all(&buf[..n])?;
        size += n as u64;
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
    let (sha256, _) = crate::hash::sha256_file(path)?;
    let mut zip = archive_checked(path, &|| false, false, &mut crate::task::NoProgress)?;
    let (mut entries, mut records, mut manifest) = (std::collections::BTreeMap::new(), Vec::new(), None);
    for i in 0..zip.len() {
        let mut entry = zip.by_index(i).map_err(zip_error)?;
        let name = entry.name().map_err(zip_error)?.into_owned();
        let declared = entry.size();
        let mut bytes = Vec::new();
        let (sha, size) = if name == crate::manifest::KILN_MANIFEST {
            copy_hashed(&mut entry, &mut bytes, declared, &mut crate::task::NoProgress)?
        } else {
            copy_hashed(&mut entry, &mut std::io::sink(), declared, &mut crate::task::NoProgress)?
        };
        if entry.is_dir() {
            entries.insert(name, None);
            continue;
        }
        if name == crate::manifest::KILN_MANIFEST { manifest = Some(bytes); }
        records.push(crate::hash::Record { path: name.clone(), size, sha256: sha.clone() });
        entries.insert(name, Some((sha, size)));
    }
    let m = crate::manifest::parse_kiln(&crate::manifest::decode_text(&manifest.ok_or_else(|| Error::invalid(".kiln has no kiln.mod.json"))?))?;
    let kiln = m.kiln_range().map(str::to_owned);
    Ok(Content { sha256, id: m.id, name: m.name, identity: crate::hash::mod_identity_records(records)?, kiln, entries })
}
#[cfg(not(feature = "zip"))]
pub fn content(_: &Path) -> Result<Content> { Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support")) }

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
        let plain = |m: &std::fs::Metadata| !m.file_type().is_symlink() && !crate::hash::is_reparse_point(m);
        if !std::fs::symlink_metadata(root).is_ok_and(|m| m.is_dir() && plain(&m)) {
            return false;
        }
        let mut expected = std::collections::HashSet::new();
        for name in self.entries.keys() {
            let mut key = name.trim_end_matches('/');
            while expected.insert(key.to_string()) && let Some(i) = key.rfind('/') {
                key = &key[..i];
            }
        }
        let mut pending = vec![(root.to_path_buf(), String::new())];
        while let Some((dir, prefix)) = pending.pop() {
            let Ok(list) = std::fs::read_dir(&dir) else { return false };
            for e in list {
                let Some((path, meta, name)) = e.ok().and_then(|e| {
                    let name = e.file_name().to_str().map(|n| if prefix.is_empty() { n.to_string() } else { format!("{prefix}/{n}") })?;
                    Some((e.path(), std::fs::symlink_metadata(e.path()).ok()?, name))
                }) else { return false };
                if !plain(&meta) {
                    return false;
                }
                if !expected.remove(&name) {
                    if set_aside && meta.is_dir() && prefix == "assets" && name["assets/".len()..].starts_with(PREV_PREFIX) {
                        continue;
                    }
                    if !cook_output(&name, meta.is_dir()) {
                        return false;
                    }
                } else if meta.is_dir() {
                    if matches!(self.entries.get(&name), Some(Some(_))) {
                        return false;
                    }
                } else if !meta.permissions().readonly() || !matches!(self.entries.get(&name), Some(Some((sha, size)))
                    if *size == meta.len() && crate::hash::sha256_file(&path).is_ok_and(|(have, _)| have == *sha)) {
                    return false;
                }
                if meta.is_dir() {
                    pending.push((path, name));
                }
            }
        }
        expected.is_empty()
    }

    /// Unpacks the package at `package` into `root` as Kiln.Host does, unless `root` holds it already ([`complete`]:
    /// a cook's files there are kept then, and what an earlier cook set aside: the cook that comes next puts it back or
    /// clears it). A damaged folder is replaced whole, by a complete one made beside it, but never while a running game
    /// has it open ([`in_use`]: `GameRunning`, nothing moved).
    #[cfg(feature = "zip")]
    pub fn unpack(&self, package: &Path, root: &Path) -> Result<()> {
        if self.holds(root, true) {
            return Ok(());
        }
        // asked before the work, and again right before the folder moves
        let not_in_use = || -> Result<()> {
            if std::fs::symlink_metadata(root).is_ok() && in_use(root) {
                return Err(Error::new(ErrorCode::GameRunning, format!("{}: a running game has this mod package's files open. Close the game first", root.display())));
            }
            Ok(())
        };
        not_in_use()?;
        let expanded = self.entries.values().flatten().map(|(_, n)| *n).sum();
        crate::mod_size::room(root, 0, expanded, self.cookable() && !self.ships_cooked(), self.entries.len() as u64)?;
        let parent = root.parent().ok_or_else(|| Error::invalid("no package folder"))?;
        std::fs::create_dir_all(parent).map_err(crate::util::io_at(parent, "creating"))?;
        if std::fs::symlink_metadata(parent).is_ok_and(|m| m.file_type().is_symlink() || crate::hash::is_reparse_point(&m)) {
            return Err(Error::new(ErrorCode::Refused, format!("{}: the package folder is a link", parent.display())));
        }
        let staging = crate::library::TempDir::new(parent, "tmp")?;
        let mut zip = archive_checked(package, &|| false, false, &mut crate::task::NoProgress)?;
        let changed = || Error::new(ErrorCode::HashMismatch, format!("{}: the package changed while it was unpacked", package.display()));
        if zip.len() != self.entries.len() { return Err(changed()); }
        for i in 0..zip.len() {
            let mut entry = zip.by_index(i).map_err(zip_error)?;
            let name = entry.name().map_err(zip_error)?.into_owned();
            let expected = self.entries.get(&name).ok_or_else(changed)?;
            if expected.is_none() != entry.is_dir() || expected.as_ref().map_or(0, |v| v.1) != entry.size() { return Err(changed()); }
            let path = staging.path().join(name.trim_end_matches('/'));
            std::fs::create_dir_all(if entry.is_dir() { &path } else { path.parent().unwrap_or(staging.path()) })?;
            if entry.is_dir() {
                continue;
            }
            let mut file = std::fs::File::create_new(&path).map_err(crate::util::io_at(&path, "creating"))?;
            let size = entry.size();
            if Some(copy_hashed(&mut entry, &mut file, size, &mut crate::task::NoProgress)?) != *expected {
                return Err(Error::new(ErrorCode::HashMismatch, format!("{}: the package changed while it was unpacked", package.display())));
            }
            let mut perms = file.metadata()?.permissions();
            perms.set_readonly(true);
            file.set_permissions(perms)?;
        }
        // what is there (damaged, or a link: moved as a link, never followed) goes once the new folder is in its place
        not_in_use()?;
        let damaged = staging.path().with_extension("old");
        let replaced = std::fs::symlink_metadata(root).is_ok();
        if replaced {
            std::fs::rename(root, &damaged).map_err(crate::util::io_at(root, "moving aside"))?;
        }
        std::fs::rename(staging.path(), root).map_err(crate::util::io_at(root, "creating"))?;
        staging.keep();
        if replaced {
            let _ = crate::util::make_tree_writable(&damaged);
            let _ = std::fs::remove_dir_all(&damaged).or_else(|_| std::fs::remove_file(&damaged));
        }
        Ok(())
    }
    #[cfg(not(feature = "zip"))]
    pub fn unpack(&self, _: &Path, _: &Path) -> Result<()> { Err(Error::new(ErrorCode::Unsupported, ".kiln needs zip support")) }
}

/// Prepare an internal Library folder, without unpacking executable code or content. The ordinary Library import
/// keeps its update, profile, rollback, icon and list behavior; profile rendering points the host at the package file.
#[cfg(feature = "zip")]
pub fn stage(path: &Path, parent: &Path) -> Result<crate::library::TempDir> {
    stage_with(path, parent, &mut crate::task::NoProgress)
}

#[cfg(feature = "zip")]
pub(crate) fn stage_with(path: &Path, parent: &Path, progress: &mut dyn crate::task::Progress) -> Result<crate::library::TempDir> {
    let input = std::fs::File::open(path)?;
    let size = input.metadata()?.len();
    crate::mod_size::file_size(size)?;
    crate::mod_size::room(parent, size, 0, false, 1)?;
    let tmp = crate::library::TempDir::new(parent, "kiln-mod-package")?;
    let snapshot = tmp.path().join(".package");
    crate::task::stream(input, std::fs::File::create_new(&snapshot)?, size, progress, "Copying mod")?;
    let mut zip = archive_checked(&snapshot, &|| false, true, progress)?;
    let mut entry = zip.by_name(crate::manifest::KILN_MANIFEST).map_err(zip_error)?;
    mirror(&mut entry, &tmp.path().join(crate::manifest::KILN_MANIFEST))?;
    drop(entry);
    let parsed = crate::manifest::parse_kiln(&crate::manifest::read_text(&tmp.path().join(crate::manifest::KILN_MANIFEST))?)?;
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
fn mirror(entry: &mut zip::read::ZipFile<'_, std::fs::File>, target: &Path) -> Result<()> {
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
    report: &mut crate::library::ImportReport, progress: &mut dyn crate::task::Progress) -> Result<()> {
    #[cfg(feature = "zip")]
    let tmp = stage_with(path, &dirs.library(), progress)?;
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
    let temp = crate::library::TempDir::new(&std::env::temp_dir(), "kiln-release-audit")?;
    let package = temp.path().join("audit.kiln");
    let mut member = zip.by_index(0).map_err(zip_error)?;
    let declared = member.size();
    if declared > policy::MAX_ZIP_BYTES { return Err(policy::Refusal::new("too-large", None, policy::ASSET_LIMIT).into()); }
    let size = std::io::copy(&mut member.by_ref().take(declared.saturating_add(1)), &mut std::fs::File::create(&package)?)?;
    if size != declared { return Err(Error::invalid(".kiln release member size mismatch")); }
    let _mod = stage(&package, temp.path())?; // requires the managed kiln.mod.json too: no native .kiln packages
    let normalized = temp.path().join("audit.zip");
    if !artifact::normalize_root(&package, &normalized)? { return Err(Error::invalid(".kiln needs kiln.mod.json at its root")); }
    artifact::audit(&normalized, input)
}

#[cfg(all(test, feature = "zip"))]
mod reader_tests {
    use super::*;

    fn pack(at: &Path, files: &[(&str, &[u8])]) {
        use std::io::Write;
        let mut z = zip::ZipWriter::new(std::fs::File::create(at).unwrap());
        for (name, data) in files {
            z.start_file(*name, zip::write::SimpleFileOptions::default()).unwrap();
            z.write_all(data).unwrap();
        }
        z.finish().unwrap();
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
}
