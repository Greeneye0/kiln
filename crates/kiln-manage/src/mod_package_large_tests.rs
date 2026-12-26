//! Size and progress rules shared by preview, import and the cook's parallel reader.
use super::*;
use crate::task::{NoProgress, Progress};
use std::io::Write;

const MANIFEST: &[u8] = br#"{"id":"large","name":"Large","version":"1.0.0","apiVersion":"0.2"}"#;

fn fixture() -> crate::library::TempDir {
    crate::library::TempDir::new(&std::env::temp_dir(), "km-large-reader").unwrap()
}

fn package(path: &Path, assets: usize, size: usize) {
    let mut zip = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
    let opt = zip::write::SimpleFileOptions::default().compression_method(zip::CompressionMethod::Stored);
    zip.start_file("kiln.mod.json", opt).unwrap();
    zip.write_all(MANIFEST).unwrap();
    for i in 0..assets {
        zip.start_file(format!("asset{i}"), opt).unwrap();
        std::io::copy(&mut std::io::Read::take(std::io::repeat(17), size as u64), &mut zip).unwrap();
    }
    zip.finish().unwrap();
}

// Change only the directory. A size refusal has to precede decompression or a bad local header.
fn declare(path: &Path, index: usize, size: u64) {
    let mut bytes = std::fs::read(path).unwrap();
    let at = bytes.windows(4).enumerate().filter(|(_, s)| *s == b"PK\x01\x02").nth(index).unwrap().0;
    bytes[at + 24..at + 28].copy_from_slice(&u32::try_from(size).unwrap_or(u32::MAX).to_le_bytes());
    if size >= u32::MAX as u64 {
        let cut = at + 46 + u16::from_le_bytes(bytes[at + 28..at + 30].try_into().unwrap()) as usize;
        let extra = u16::from_le_bytes(bytes[at + 30..at + 32].try_into().unwrap());
        bytes[at + 30..at + 32].copy_from_slice(&(extra + 12).to_le_bytes());
        bytes.splice(cut..cut, [1, 0, 8, 0].into_iter().chain(size.to_le_bytes()));
        let n = bytes.len() - 22 + 12;
        let len = u32::from_le_bytes(bytes[n..n + 4].try_into().unwrap());
        bytes[n..n + 4].copy_from_slice(&(len + 12).to_le_bytes());
    }
    std::fs::write(path, bytes).unwrap();
}

fn refused_before_inflating(path: &Path, why: &str) {
    for workers in [1, 16] {
        let (error, reads) = fast_read::counters::measure(|| content_until(path, workers, &|| false).unwrap_err());
        assert!(error.message.contains(why), "{workers} workers: {error:?}");
        assert_eq!((reads.zip_entries_inflated, reads.zip_whole_hashes), (0, 0));
        assert!(preview_manifest(path, &mut NoProgress).unwrap_err().message.contains(why));
        assert!(game_space(path, 0, &mut NoProgress).unwrap_err().message.contains(why));
    }
}

#[test]
fn zip64_entry_over_the_file_limit_stops_before_inflating() {
    let dir = fixture();
    let path = dir.path().join("mod.kiln");
    package(&path, 4, 200 << 10);
    declare(&path, 4, crate::mod_size::FILE + 1);
    refused_before_inflating(&path, "64 GiB");
}

#[test]
fn declared_sum_stops_before_inflating_an_earlier_entry() {
    let dir = fixture();
    let path = dir.path().join("mod.kiln");
    package(&path, 4, 200 << 10);
    declare(&path, 3, 2 << 30);
    declare(&path, 4, 2 << 30);
    refused_before_inflating(&path, "4096 MiB");
}

#[test]
fn manifest_cap_precedes_capture() {
    let dir = fixture();
    let path = dir.path().join("mod.kiln");
    package(&path, 4, 200 << 10);
    declare(&path, 0, (4 << 20) + 1);
    refused_before_inflating(&path, "4 MiB");
}

#[cfg(target_os = "linux")]
#[test]
fn too_large_container_is_refused_before_the_directory_is_read() {
    use std::os::unix::fs::MetadataExt;
    let dir = fixture();
    let path = dir.path().join("mod.kiln");
    let mut f = std::fs::File::create(&path).unwrap();
    f.set_len(crate::mod_size::FILE + 1).unwrap();
    assert_eq!(f.metadata().unwrap().blocks(), 0);
    // An empty ZIP at the end keeps even a reader missing the new bounds from searching the hole.
    std::io::Seek::seek(&mut f, std::io::SeekFrom::End(0)).unwrap();
    f.write_all(b"PK\x05\x06").unwrap();
    f.write_all(&[0; 18]).unwrap();
    let error = archive_checked(&path, &|| false, false).err().unwrap();
    assert_eq!(error.code, ErrorCode::Refused);
    assert!(error.message.contains("64 GiB"));
}

#[test]
fn a_wrong_size_cannot_publish_or_write_the_extra_byte() {
    let mut buf = [0; 2];
    for actual in [2, 4] {
        let mut written = Vec::new();
        let data = [0; 4];
        let result = copy_hashed_until(&mut &data[..actual], &mut written, 3, &mut buf, &|| false);
        assert!(result.is_err() && written.len() <= 3, "{result:?}, {} written", written.len());
    }
}

#[test]
fn preview_checks_headers_without_an_asset_pass() {
    let dir = fixture();
    let path = dir.path().join("mod.kiln");
    package(&path, 4, 200 << 10);
    let (m, count) = fast_read::counters::measure(|| preview_manifest(&path, &mut NoProgress).unwrap());
    assert_eq!(m.id, "large");
    assert_eq!((count.zip_entries_inflated, count.zip_whole_hashes), (0, 0));
    let mut bytes = std::fs::read(&path).unwrap();
    let at = bytes.windows(6).position(|s| s == b"asset3").unwrap();
    bytes[at] = b'b';
    std::fs::write(&path, bytes).unwrap();
    assert!(preview_manifest(&path, &mut NoProgress).is_err());
}

#[test]
fn changed_size_stops_before_unpacking_what_was_not_budgeted() {
    let dir = fixture();
    let path = dir.path().join("mod.kiln");
    package(&path, 1, 1);
    let c = content(&path).unwrap();
    package(&path, 1, 2);
    let out = dir.path().join("out");
    let (err, reads) = fast_read::counters::measure(|| c.unpack_until(&path, &out, 8, &|| false).unwrap_err());
    assert_eq!(err.code, ErrorCode::HashMismatch);
    assert_eq!(reads.zip_entries_inflated, 0);
    assert!(!out.exists());
}

struct Cancel(std::thread::ThreadId, bool);
impl Cancel {
    fn new() -> Self { Self(std::thread::current().id(), false) }
}
impl Progress for Cancel {
    fn report(&mut self, _: Option<f32>, text: &str) {
        assert_eq!(std::thread::current().id(), self.0);
        self.1 |= text.contains("MiB");
    }
    fn canceled(&self) -> bool {
        assert_eq!(std::thread::current().id(), self.0);
        self.1
    }
}

#[test]
fn report_and_cancel_in_one_entry_and_across_workers() {
    let dir = fixture();
    let path = dir.path().join("mod.kiln");
    for (workers, count, size) in [(1, 1, 9 << 20), (16, 16, 512 << 10)] {
        package(&path, count, size);
        fast_read::with_test_workers(workers, || {
            assert_eq!(validate_with(&path, &mut Cancel::new()).unwrap_err().code, ErrorCode::Canceled);
            assert_eq!(manifest_with(&path, &|| false, &mut Cancel::new()).unwrap_err().code, ErrorCode::Canceled);
            assert_eq!(logical_hash_with(&path, &mut Cancel::new()).unwrap_err().code, ErrorCode::Canceled);
        });
    }
}

#[test]
fn folder_hash_reports_cumulative_bytes_on_the_caller() {
    let dir = fixture();
    for i in 0..16 { std::fs::write(dir.path().join(i.to_string()), vec![9; 512 << 10]).unwrap(); }
    fast_read::with_test_workers(16, || {
        let err = crate::hash::records_with(dir.path(), true, &mut Cancel::new()).unwrap_err();
        assert_eq!(err.code, ErrorCode::Canceled);
    });
}
