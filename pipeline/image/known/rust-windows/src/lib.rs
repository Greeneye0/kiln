// SPDX-License-Identifier: MIT
use std::fmt::Write;

/// # Safety
/// `out` points to `size` bytes.
#[unsafe(no_mangle)]
pub unsafe extern "system" fn known(out: *mut u8, size: usize) -> usize {
    let mut s = String::new();
    let _ = write!(s, "{} {:?}", file!(), std::env::current_exe());
    let n = s.len().min(size);
    unsafe { std::ptr::copy_nonoverlapping(s.as_ptr(), out, n) };
    n
}
