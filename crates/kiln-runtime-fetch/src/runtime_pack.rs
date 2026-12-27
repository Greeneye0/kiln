//! The runtime a launcher is paired with (feature `runtime-pack`): the pin that names it, and the smaller form it is
//! downloaded in.
//!
//! **The pin** ([`RuntimePin`], `kiln-runtime-pin.json`) is made from the finished runtime bundle of a release, before
//! that release's launchers are compiled, and built into them. It has two identities, and both must hold:
//! - `release`: the published name (`0.2.0-dev.33.22`, a test build's `0.2.0-dev.33.22-beta.1`). It is the folder and
//!   the tag the files are downloaded from, and nothing else.
//! - `version`: the bundle's whole version with its build metadata (`0.2.0-dev.33.22+20261220.f50e8e2`), as its
//!   `kiln-runtime.json` says it. It is which runtime this is. Two bundles with the same SemVer precedence are two
//!   runtimes.
//!
//! Besides these: the size and SHA-256 of the manifest's own bytes, of the bundle's zip and of the pack, and where each
//! is. Addresses are not free text: they are the ones [`urls`] gives for the release's name, and a pin that says others
//! is refused, so a stale or edited pin never reaches another release's files.
//!
//! **The pack** (`kiln-runtime-<kiln>.tar.zst`) holds the bundle's files uncompressed in a USTAR archive, compressed as
//! one with zstd: the manifest first, as its exact bytes, then every file in the manifest's order (its paths sorted
//! bytewise). [`rebuild_zip`] reads it once, front to back, checks every file against the pinned manifest and writes the
//! bundle's zip with the one writer of bundles ([`kiln_manage::bundle`]). The result must be the published zip, byte for byte:
//! its size and SHA-256 are in the pin. A machine whose result differs takes the zip itself.
//!
//! No part of this module reaches the network.

use kiln_manage::bundle::{self, RuntimeBundle, MANIFEST};
use kiln_manage::task::Progress;
use kiln_manage::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::io::{BufReader, Read, Write};
use std::path::{Path, PathBuf};

pub const PIN_FORMAT: u32 = 1;
/// The file a release's launchers are built from.
pub const PIN_FILE: &str = "kiln-runtime-pin.json";
/// zstd's window, as a power of two: 128 MiB, what reading a pack takes in memory at most.
pub const WINDOW_LOG: u32 = 27;
const LEVEL: i32 = 19;
const BLOCK: u64 = 512;

/// Bytes known by their size and SHA-256 (lower-case hex).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct PinnedBytes {
    pub size: u64,
    pub sha256: String,
}

/// A published file.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct PinnedArtifact {
    pub name: String,
    pub size: u64,
    pub sha256: String,
    /// The size of the tar inside (the pack only).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tar_size: Option<u64>,
    /// Where it is, in the order to ask.
    pub urls: Vec<String>,
}

/// See the module.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct RuntimePin {
    pub format: u32,
    pub release: String,
    pub version: String,
    /// `kiln-runtime.json`, as its bytes are in the bundle.
    pub manifest: PinnedBytes,
    pub zip: PinnedArtifact,
    pub pack: PinnedArtifact,
    /// What the manifest says without its `files` (empty here): the parts, the sides, the game builds it knows, when it
    /// was built. So a launcher can offer the runtime before it is downloaded exactly as it does afterwards. The pack's
    /// own manifest must say the same.
    pub about: bundle::RuntimeManifest,
}

/// The manifest as [`RuntimePin::about`] holds it.
fn without_files(m: &bundle::RuntimeManifest) -> bundle::RuntimeManifest {
    bundle::RuntimeManifest { files: Vec::new(), ..m.clone() }
}

/// Where a release's runtime files are: Kiln's downloads, then the release on GitHub (tools/release/publish.sh and
/// github-draft.sh put them there).
pub fn urls(release: &str, file: &str) -> Vec<String> {
    vec![
        format!("https://frostdev.io/kiln/downloads/{release}/runtime/{file}"),
        format!("https://github.com/frostdev-ops/kiln/releases/download/v{release}/{file}"),
    ]
}

/// A bundle's published names carry its Kiln version without the build metadata, also in a test build's folder.
fn published(version: &str, extension: &str) -> String {
    format!("kiln-runtime-{}.{extension}", kiln_of(version))
}

fn kiln_of(version: &str) -> &str {
    version.split('+').next().unwrap_or(version)
}

fn bad(why: impl Into<String>) -> Error {
    Error::new(ErrorCode::Schema, format!("The runtime pin is not valid: {}.", why.into()))
}

fn is_sha256(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

/// Does `release` name a release of `kiln`: that version, or one of its test builds (`<kiln>-beta.<n>`)?
fn names_release(release: &str, kiln: &str) -> bool {
    release == kiln
        || release.strip_prefix(kiln).and_then(|r| r.strip_prefix("-beta.")).is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()))
}

impl RuntimePin {
    pub fn parse(text: &str) -> Result<RuntimePin> {
        let pin: RuntimePin = serde_json::from_str(text).map_err(|e| bad(e.to_string()))?;
        pin.check()?;
        Ok(pin)
    }

    /// The Kiln version without the build metadata.
    pub fn kiln(&self) -> &str {
        kiln_of(&self.version)
    }

    /// The bundle as the launcher lists it once it is at `file`, also while it is not there yet.
    pub fn bundle(&self, file: &Path) -> RuntimeBundle {
        bundle::describe_as(file, &self.about, self.zip.sha256.clone(), self.about.created.clone())
    }

    /// The pin's own rules.
    pub fn check(&self) -> Result<()> {
        if self.format != PIN_FORMAT {
            return Err(bad(format!("format {} (this Kiln reads {PIN_FORMAT})", self.format)));
        }
        let kiln = self.kiln();
        let plain = |s: &str| !s.is_empty() && s.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'.' || b == b'-');
        if !plain(kiln) || kiln_manage::semver::SemVersion::parse(kiln).is_err() {
            return Err(bad(format!("{:?} is no Kiln version", self.version)));
        }
        // the build metadata is the half of the version that tells two builds of one release apart
        let build = self.version.strip_prefix(kiln).and_then(|r| r.strip_prefix('+')).unwrap_or("");
        if !plain(build) {
            return Err(bad(format!("{:?} has no build metadata", self.version)));
        }
        if !names_release(&self.release, kiln) {
            return Err(bad(format!("{:?} is not a release of {kiln}", self.release)));
        }
        if !is_sha256(&self.manifest.sha256) || self.manifest.size == 0 || self.manifest.size > bundle::MAX_MANIFEST {
            return Err(bad("the manifest's size or SHA-256"));
        }
        for (a, extension) in [(&self.zip, "zip"), (&self.pack, "tar.zst")] {
            let name = published(&self.version, extension);
            if a.name != name {
                return Err(bad(format!("{:?} is not {name}", a.name)));
            }
            if !is_sha256(&a.sha256) || a.size == 0 {
                return Err(bad(format!("the size or SHA-256 of {name}")));
            }
            if a.urls != urls(&self.release, &name) {
                return Err(bad(format!("the addresses of {name} are not those of release {}", self.release)));
            }
        }
        if self.about.version != self.version || self.about.kiln != kiln || !self.about.files.is_empty() {
            return Err(bad("what it says about the runtime is another runtime's, or lists files"));
        }
        bundle::validate(&self.about)?;
        if self.zip.tar_size.is_some() || !self.pack.tar_size.is_some_and(|n| n > 0 && n.is_multiple_of(BLOCK)) {
            return Err(bad("the pack's tar size"));
        }
        Ok(())
    }
}

/// Counts what goes through it.
struct Counted<T> {
    inner: T,
    n: u64,
}

impl<R: Read> Read for Counted<R> {
    fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
        let n = self.inner.read(buf)?;
        self.n += n as u64;
        Ok(n)
    }
}

impl<W: Write> Write for Counted<W> {
    fn write(&mut self, buf: &[u8]) -> std::io::Result<usize> {
        let n = self.inner.write(buf)?;
        self.n += n as u64;
        Ok(n)
    }

    fn flush(&mut self) -> std::io::Result<()> {
        self.inner.flush()
    }
}

/// When the bundle was built, as the zip's entries and the tar's carry it.
fn epoch(m: &bundle::RuntimeManifest) -> Result<i64> {
    m.created.as_deref().and_then(kiln_manage::util::parse_rfc3339).filter(|t| *t >= 0)
        .ok_or_else(|| Error::new(ErrorCode::Schema, format!("{MANIFEST}: no usable `created` time")))
}

fn pin_of(path: &Path, version: &str, release: &str, extension: &str, tar_size: Option<u64>) -> Result<PinnedArtifact> {
    let (sha256, size) = kiln_manage::hash::sha256_file(path)?;
    let name = published(version, extension);
    Ok(PinnedArtifact { urls: urls(release, &name), name, size, sha256, tar_size })
}

/// Makes the pack of a bundle's zip and its pin: `<out>/<pack>` and the pin returned. The bundle is verified first, and
/// the pack is proven last: the zip made again from it must be `zip`, byte for byte. A release uses it.
pub fn write_pack(zip: &Path, out: &Path, release: &str, progress: &mut dyn Progress) -> Result<(PathBuf, RuntimePin)> {
    if bundle::is_folder(zip) {
        return Err(Error::invalid(format!("{}: a pack is made from a bundle's zip", zip.display())));
    }
    let m = bundle::verify(zip, progress)?;
    let text = bundle::manifest_bytes(zip)?;
    if !names_release(release, kiln_of(&m.version)) {
        return Err(Error::invalid(format!("{release} is not a release of {} ({})", kiln_of(&m.version), zip.display())));
    }
    let mtime = epoch(&m)? as u64;
    std::fs::create_dir_all(out).map_err(kiln_manage::util::io_at(out, "creating"))?;
    let pack = out.join(published(&m.version, "tar.zst"));
    let tmp = kiln_manage::util::with_suffix(&pack, ".tmp");
    let at = |e: std::io::Error| kiln_manage::util::io_at(&tmp, "writing")(e);
    let file = std::fs::File::create(&tmp).map_err(at)?;
    let mut z = zstd::stream::write::Encoder::new(file, LEVEL).map_err(at)?;
    z.window_log(WINDOW_LOG).map_err(at)?;
    z.long_distance_matching(true).map_err(at)?;
    z.include_checksum(true).map_err(at)?;
    // Pin the compression mode, worker count and job boundaries even on a one-core builder. No flush
    // between entries. Scheduling can change when a block finishes, never which bytes go into it.
    #[cfg(feature = "runtime-pack-mt")]
    {
        z.multithread(6).map_err(at)?;
        z.set_parameter(zstd::zstd_safe::CParameter::JobSize(16 << 20)).map_err(at)?;
    }
    // the tar's size beforehand (a header and whole blocks per file, two empty blocks at the end): zstd then takes no
    // more memory than the data needs, and refuses to finish with another size
    let blocks = |n: u64| BLOCK + n.div_ceil(BLOCK) * BLOCK;
    let planned = blocks(text.len() as u64) + m.files.iter().map(|f| blocks(f.size)).sum::<u64>() + 2 * BLOCK;
    z.set_pledged_src_size(Some(planned)).map_err(at)?;
    let mut tar = tar::Builder::new(Counted { inner: z, n: 0 });
    let mut add = |name: &str, mode: u32, data: &[u8]| -> Result<()> {
        let mut h = tar::Header::new_ustar();
        h.set_entry_type(tar::EntryType::Regular);
        h.set_path(name).map_err(|e| Error::new(ErrorCode::Schema, format!("{name} does not fit into a USTAR archive: {e}")))?;
        h.set_mode(mode);
        h.set_uid(0);
        h.set_gid(0);
        h.set_mtime(mtime);
        h.set_size(data.len() as u64);
        h.set_cksum();
        tar.append(&h, data).map_err(at)
    };
    add(MANIFEST, 0o644, &text)?;
    let total = m.files.iter().map(|f| f.size).sum::<u64>().max(1);
    let mut done = 0u64;
    for f in &m.files {
        if progress.canceled() {
            return Err(Error::new(ErrorCode::Canceled, "canceled"));
        }
        let data = bundle::read_file(zip, &f.path, f.size)?;
        add(&f.path, if bundle::executable(&f.path, &f.component) { 0o755 } else { 0o644 }, &data)?;
        done += f.size;
        progress.report(Some(done as f32 / total as f32), &format!("packed {}", f.path));
    }
    let counted = tar.into_inner().map_err(at)?;
    let tar_size = counted.n;
    counted.inner.finish().map_err(at)?.sync_all().map_err(at)?;
    kiln_manage::util::rename_replace(&tmp, &pack)?;
    let pin = RuntimePin {
        format: PIN_FORMAT,
        release: release.to_string(),
        version: m.version.clone(),
        manifest: PinnedBytes { size: text.len() as u64, sha256: kiln_manage::hash::sha256_hex(&text) },
        zip: pin_of(zip, &m.version, release, "zip", None)?,
        pack: pin_of(&pack, &m.version, release, "tar.zst", Some(tar_size))?,
        about: without_files(&m),
    };
    pin.check()?;
    let proof = out.join(format!("{}.proof", pin.zip.name));
    let proven = rebuild_zip(&pack, &pin, &proof, progress);
    let _ = std::fs::remove_file(&proof);
    proven?;
    Ok((pack, pin))
}

/// A pack that is not what the pin says. Its own code, so a caller can take the bundle's zip instead.
fn wrong(pack: &Path, why: impl std::fmt::Display) -> Error {
    Error::new(ErrorCode::HashMismatch, format!("{}: {why}", pack.display()))
}

/// Writes the bundle's zip to `out` from its pack. `pack` must have been checked against the pin's size and SHA-256
/// already. Every file is checked against the pinned manifest before it is written, and the zip against the pin at the
/// end; on any error `out` is removed. `HashMismatch`: the pack, or what this machine made of it, is not the pinned
/// runtime. Returns the manifest of what it wrote ([`check_zip`]).
pub fn rebuild_zip(pack: &Path, pin: &RuntimePin, out: &Path, progress: &mut dyn Progress) -> Result<bundle::RuntimeManifest> {
    let r = rebuild(pack, pin, out, progress);
    if r.is_err() {
        let _ = std::fs::remove_file(out);
    }
    r
}

fn rebuild(pack: &Path, pin: &RuntimePin, out: &Path, progress: &mut dyn Progress) -> Result<bundle::RuntimeManifest> {
    pin.check()?;
    let tar_size = pin.pack.tar_size.unwrap_or_default();
    let unreadable = |e: std::io::Error| wrong(pack, e);
    let file = std::fs::File::open(pack).map_err(kiln_manage::util::io_at(pack, "opening"))?;
    let mut z = zstd::stream::read::Decoder::new(file).map_err(unreadable)?;
    z.window_log_max(WINDOW_LOG).map_err(unreadable)?;
    // never more than the tar the pin says, whatever the compressed data would give
    let mut tar = tar::Archive::new(Counted { inner: BufReader::with_capacity(1 << 20, z.take(tar_size + 1)), n: 0 });
    {
        let mut entries = tar.entries().map_err(unreadable)?.raw(true);
        let mut next = |name: &str, size: u64, sha256: &str| -> Result<Vec<u8>> {
            let mut e = entries.next().ok_or_else(|| wrong(pack, format!("it ends before {name}")))?.map_err(unreadable)?;
            let h = e.header();
            if h.as_ustar().is_none() || h.entry_type() != tar::EntryType::Regular {
                return Err(wrong(pack, format!("the entry at {name} is not a plain USTAR file")));
            }
            if *h.path_bytes() != *name.as_bytes() || h.entry_size().map_err(unreadable)? != size {
                return Err(wrong(pack, format!("{name} ({size} bytes) is not the entry at its place")));
            }
            let mut data = Vec::with_capacity(usize::try_from(size).unwrap_or(0));
            e.read_to_end(&mut data).map_err(unreadable)?;
            if data.len() as u64 != size || kiln_manage::hash::sha256_hex(&data) != sha256 {
                return Err(wrong(pack, format!("{name} does not have the SHA-256 it should")));
            }
            Ok(data)
        };
        let text = next(MANIFEST, pin.manifest.size, &pin.manifest.sha256)?;
        let m = bundle::parse_manifest(&text)?;
        if m.version != pin.version {
            return Err(wrong(pack, format!("it holds runtime {}, not {}", m.version, pin.version)));
        }
        if without_files(&m) != pin.about {
            return Err(wrong(pack, "its manifest says something else about the runtime than the pin"));
        }
        let mut zip = bundle::ZipOut::create(out, epoch(&m)?)?;
        let total = m.files.iter().map(|f| f.size).sum::<u64>().max(1);
        let mut done = 0u64;
        // the zip's entries are sorted bytewise with the manifest among them; the pack's files have that order already
        let mut text = Some(text);
        for f in &m.files {
            if progress.canceled() {
                return Err(Error::new(ErrorCode::Canceled, "canceled"));
            }
            if f.path.as_bytes() > MANIFEST.as_bytes()
                && let Some(text) = text.take()
            {
                zip.add(MANIFEST, &text, false)?;
            }
            let data = next(&f.path, f.size, &f.sha256)?;
            zip.add(&f.path, &data, bundle::executable(&f.path, &f.component))?;
            done += f.size;
            progress.report(Some((done as f64 / total as f64) as f32), &format!("Unpacking Kiln {}", pin.kiln()));
        }
        if let Some(text) = text {
            zip.add(MANIFEST, &text, false)?;
        }
        if entries.next().is_some() {
            return Err(wrong(pack, "it has a file its manifest does not list"));
        }
        zip.finish()?;
    }
    // after the last file: the end of the tar (two empty blocks), and nothing else
    let mut rest = tar.into_inner();
    let mut buf = [0u8; 4096];
    loop {
        let n = rest.read(&mut buf).map_err(unreadable)?;
        if n == 0 {
            break;
        }
        if buf[..n].iter().any(|b| *b != 0) {
            return Err(wrong(pack, "there is data after its last file"));
        }
    }
    if rest.n != tar_size {
        return Err(wrong(pack, format!("its tar is not the {tar_size} bytes it should be")));
    }
    check_zip(out, pin).map_err(|e| if e.code == ErrorCode::HashMismatch { wrong(pack, "the runtime ZIP made from it here is not the published one") } else { e })
}

/// Whether `zip` is exactly the pinned bundle: its size and SHA-256, every byte read now, and the manifest inside it. The
/// one answer to "may this be used as the paired runtime"; a bundle's name or version alone never is. Returns that
/// manifest: an install goes by it ([`bundle::verify_checked`]), not by whatever is at the path a moment later.
pub fn check_zip(zip: &Path, pin: &RuntimePin) -> Result<bundle::RuntimeManifest> {
    let no = |what: &str| Error::new(ErrorCode::HashMismatch, format!("{} is not Kiln {}: {what}.", zip.display(), pin.version));
    let meta = std::fs::symlink_metadata(zip).map_err(kiln_manage::util::io_at(zip, "reading"))?;
    if !meta.is_file() {
        return Err(no("it is not a plain file"));
    }
    if meta.len() != pin.zip.size || kiln_manage::util::sha256(zip)? != pin.zip.sha256 {
        return Err(no("its size or SHA-256 differs"));
    }
    let text = bundle::manifest_bytes(zip)?;
    if text.len() as u64 != pin.manifest.size || kiln_manage::hash::sha256_hex(&text) != pin.manifest.sha256 {
        return Err(no("the manifest inside it differs"));
    }
    let m = bundle::parse_manifest(&text)?;
    if m.version != pin.version {
        return Err(no("the manifest inside it differs"));
    }
    Ok(m)
}
