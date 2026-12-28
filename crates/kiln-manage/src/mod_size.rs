//! On-disk mod files. Small inputs read into memory (icons, DLL inspection, settings) keep their own bounds.
use crate::{Error, ErrorCode, Result};
use std::path::Path;

pub(crate) const FILE: u64 = 64 << 30;
pub(crate) const PACK: u64 = 2 * FILE;
#[cfg(all(feature = "zip", feature = "http"))]
pub(crate) const SITE_UPLOAD: u64 = 4 << 30;
/// What Crucible takes from somebody who is not signed in: a file, and a pack.
#[cfg(all(feature = "zip", feature = "http"))]
pub(crate) const SITE_ANONYMOUS: (u64, u64) = (256 << 20, 512 << 20);
pub(crate) const INSPECT: u64 = 512 << 20;

/// Keep at least the former allowances for plain imports (1 GiB), downloads (2 GiB) and packs (4 GiB),
/// even when very compressible. Disk space is checked separately before extraction.
pub(crate) fn expanded(packed: u64) -> u64 {
    packed.saturating_mul(128).clamp(4 << 30, PACK)
}

pub(crate) fn too_large(limit: u64) -> Error {
    Error::new(ErrorCode::Refused, format!("This archive would unpack to more than {} MiB, the limit for a download of this size.", limit >> 20))
}

pub fn file_size(size: u64) -> Result<()> {
    if size > FILE {
        return Err(Error::new(ErrorCode::Refused, format!("One file is larger than {} GiB.", FILE >> 30)));
    }
    Ok(())
}

/// Ask once on the destination volume for new bytes that must coexist. Old versions, existing downloads and
/// source files are already charged to free space. A rename costs no copy. Until a cook runs, reserve one more
/// unpacked tree for its output. Include the usual rounding, 5% and 256 MiB margin (data_folder::needed_bytes).
pub fn room(dir: &Path, package: u64, unpacked: u64, cook: bool, files: u64) -> Result<()> {
    check(crate::fetch::space(dir), footprint(package, unpacked, cook), files)
}

pub(crate) fn footprint(package: u64, unpacked: u64, cook: bool) -> u64 {
    package.saturating_add(unpacked).saturating_add(if cook { unpacked } else { 0 })
}

/// When the server supplies no size, hold the initial free-space reading and check before each write.
pub(crate) fn check(space: Option<crate::data_folder::Space>, bytes: u64, files: u64) -> Result<()> {
    if let Some(s) = space {
        let need = crate::data_folder::needed_bytes(bytes, files, s.unit);
        if bytes != 0 && need > s.free {
            return Err(Error::new(ErrorCode::Io, format!("Kiln needs {} of free disk space, but only {} is free.",
                crate::util::human_size(need), crate::util::human_size(s.free))).with_detail(serde_json::json!({"neededBytes": need, "freeBytes": s.free })));
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_new_copies_need_room_and_cooking_reserves_an_extra_tree() {
        let here = Path::new(".");
        let need = crate::data_folder::needed_bytes(13 << 30, 101, 4096);
        crate::fetch::with_free_space_for_tests(Some(need), || {
            room(here, 3 << 30, 5 << 30, true, 101).unwrap();
        });
        crate::fetch::with_free_space_for_tests(Some(need - 1), || {
            room(here, 3 << 30, 5 << 30, false, 101).unwrap();
            let detail = room(here, 3 << 30, 5 << 30, true, 101).unwrap_err().detail.unwrap();
            assert_eq!(detail["neededBytes"], need);
            assert_eq!(detail["freeBytes"], need - 1);
        });
        assert_eq!(expanded(1), 4 << 30);
        assert_eq!(expanded(64 << 20), 8 << 30);
        assert_eq!(expanded(u64::MAX), PACK);
        assert!(file_size(FILE + 1).is_err());
    }

    #[test]
    fn streamed_counts_pass_four_gib_and_wrong_lengths_stop() {
        use std::io::{Read, sink};
        struct Generated;
        impl Read for Generated {
            fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
                // The destination discards the bytes. Count without spending time filling a 10 GiB buffer.
                Ok(buf.len())
            }
        }
        let n = (10u64 << 30) + 3;
        let mut last = String::new();
        crate::task::stream(Generated.take(n), sink(), n, &mut |_: Option<f32>, s: &str| last = s.to_owned(), "Copy").unwrap();
        assert_eq!(last, "Copy (10240 MiB)");
        for actual in [2, 4] {
            assert!(crate::task::stream(Generated.take(actual), sink(), 3, &mut crate::task::NoProgress, "Copy").is_err());
        }
    }
}
