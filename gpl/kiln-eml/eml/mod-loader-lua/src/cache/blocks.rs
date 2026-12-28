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

/// Is `path` a numbered container that is longer than its blocks? (A shorter one is read in full: that costs no more.)
pub(crate) fn applies(path: &Path, len: u64) -> bool {
    let number = path.file_name().and_then(|n| n.to_str())
        .and_then(|n| n.strip_suffix(".dat"))
        .and_then(|n| n.rsplit_once('_'))
        .filter(|(stem, _)| !stem.is_empty())
        .map(|(_, number)| number);
    len > sampled_bytes() && number.is_some_and(|n| n.len() >= 3 && n.bytes().all(|b| b.is_ascii_digit()))
}

/// Is a last-write time (ns) far enough from now that a later write gets another one? A time well ahead of the clock counts
/// as old: FAT keeps local time, which another time zone or another system reads hours off.
pub(crate) fn settled(modified: u128, seen: i128, window: Duration) -> bool {
    let modified = i128::try_from(modified).unwrap_or(i128::MAX);
    seen.abs_diff(modified) > (window + COARSE).as_nanos()
}

/// CRC-64 over the length and the blocks of `file` (`len` bytes long, more than `sampled_bytes`). `progress` is told of
/// each block. A file that turns out shorter is `UnexpectedEof`.
pub(crate) fn sample(file: &mut File, len: u64, mut progress: impl FnMut(u64)) -> io::Result<u64> {
    let size = block();
    let last = len.checked_sub(size).ok_or(io::ErrorKind::UnexpectedEof)?;
    let mut buffer = vec![0u8; size as usize];
    let mut digest = CRC64.digest();
    digest.update(b"kiln-eml blocks");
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
