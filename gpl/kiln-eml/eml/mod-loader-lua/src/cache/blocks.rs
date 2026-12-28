// SPDX-License-Identifier: GPL-3.0-or-later
// kiln-eml: how one of the game's numbered containers (`<stem>_NNN.dat`, about 0.9 GiB each) is told from a changed one on a
// drive whose change time says nothing (FAT, exFAT): by its length, its last-write time and a checksum over a few blocks
// of it. prints.rs says what that sees and what it does not. The startup witness (transaction.rs) uses the same.

use std::{fs::File, io::{self, Read, Seek, SeekFrom}, path::Path, time::Duration};

use super::CRC64;

/// Blocks read of one container, spread evenly, always with its first and its last. The game's 55 containers together
/// are 440 reads and 110 MiB.
pub(crate) const BLOCKS: u64 = 8;
const BLOCK: u64 = 256 << 10;

/// FAT keeps a last-write time in steps of two seconds.
pub(crate) const COARSE: Duration = Duration::from_secs(2);

#[cfg(test)]
thread_local! {
    /// Another block size, so that the small containers of a test are looked at by blocks too.
    pub(crate) static BLOCK_OVERRIDE: std::cell::Cell<Option<u64>> = const { std::cell::Cell::new(None) };
    /// (reads, bytes) of `sample` on this thread.
    pub(crate) static SAMPLED: std::cell::Cell<(u64, u64)> = const { std::cell::Cell::new((0, 0)) };
    /// Done once, after the next first block was read: another program at work on the file meanwhile.
    pub(crate) static MEANWHILE: std::cell::RefCell<Option<Box<dyn FnOnce()>>> = const { std::cell::RefCell::new(None) };
}

fn block() -> u64 {
    #[cfg(test)]
    if let Some(size) = BLOCK_OVERRIDE.with(|b| b.get()) { return size; }
    BLOCK
}

/// Bytes `sample` reads of a container.
pub(crate) fn sampled_bytes() -> u64 { BLOCKS * block() }

/// The archive and number, only for canonical container names large enough to benefit from sampling.
pub(crate) fn candidate(path: &Path, len: u64) -> Option<(&str, usize)> {
    if len <= sampled_bytes() { return None; }
    let (stem, n) = path.file_name()?.to_str()?.strip_suffix(".dat")?.rsplit_once('_')?;
    if stem.is_empty() || n.len() < 3 || (n.len() > 3 && n.starts_with('0')) || !n.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    Some((stem, n.parse().ok()?))
}

/// Kiln writes only beyond the backup's count. Before the first backup the live header is the baseline.
/// A missing or unreadable count gives no permission to sample.
pub(super) fn vanilla(dir: &Path, stem: &str) -> Option<usize> {
    let backup = dir.join(format!("{stem}.kfc.bak"));
    let header = if backup.try_exists().ok()? { backup } else { dir.join(format!("{stem}.kfc")) };
    crate::transaction::regular(&header).ok()?;
    kfc::container::KFCFile::get_container_count(header).ok()
}

/// Is a last-write time (ns) far enough from now that a later write gets another one? A time well ahead of the clock counts
/// as old: FAT keeps local time, which another time zone or another system reads hours off.
pub(crate) fn settled(modified: u128, seen: i128, window: Duration) -> bool {
    let modified = i128::try_from(modified).unwrap_or(i128::MAX);
    seen.abs_diff(modified) > (window + COARSE).as_nanos()
}

/// CRC-64 over the file metadata and the blocks of `file` (`len` bytes long, more than `sampled_bytes`). `progress` is told of
/// each block. A file that turns out shorter is `UnexpectedEof`.
pub(crate) fn sample(file: &mut File, len: u64, mut progress: impl FnMut(u64)) -> io::Result<u64> {
    let size = block();
    let last = len.checked_sub(size).ok_or(io::ErrorKind::UnexpectedEof)?;
    let mut buffer = vec![0u8; size as usize];
    let mut digest = CRC64.digest();
    digest.update(b"kiln-eml blocks");
    // A copy or repair can preserve the length and write time. A different drive, directory slot
    // or creation time invalidates the cache even if the repair was between blocks. Never deletion proof.
    digest.update(crate::transaction::FileIdentity::of(file)?.token().as_bytes());
    if let Ok(created) = file.metadata()?.created().and_then(|t| t.duration_since(std::time::UNIX_EPOCH).map_err(io::Error::other)) {
        digest.update(&created.as_nanos().to_le_bytes());
    }
    digest.update(&len.to_le_bytes());
    for i in 0..BLOCKS {
        let at = (u128::from(last) * u128::from(i) / u128::from(BLOCKS - 1)) as u64;
        file.seek(SeekFrom::Start(at))?;
        file.read_exact(&mut buffer)?;
        digest.update(&buffer);
        progress(size);
        #[cfg(test)]
        {
            SAMPLED.with(|s| { let (reads, bytes) = s.get(); s.set((reads + 1, bytes + size)); });
            if let Some(work) = MEANWHILE.with(|m| m.borrow_mut().take()) { work(); }
        }
    }
    Ok(digest.finalize())
}
