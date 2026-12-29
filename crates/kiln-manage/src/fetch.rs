//! The disk a download, a copy or an unpacking goes to: its free space, and whether two folders are on the same one.

use std::path::Path;

thread_local! {
    static FREE: std::cell::Cell<Option<Option<u64>>> = const { std::cell::Cell::new(None) };
}

/// Runs `f` with the disk's free space answered as `free` (None: not known), for tests of the disk check.
#[doc(hidden)]
pub fn with_free_space_for_tests<R>(free: Option<u64>, f: impl FnOnce() -> R) -> R {
    struct Reset(Option<Option<u64>>);
    impl Drop for Reset {
        fn drop(&mut self) {
            FREE.with(|c| c.set(self.0));
        }
    }
    let _reset = Reset(FREE.with(|c| c.replace(Some(free))));
    f()
}

#[cfg(feature = "zip")]
pub(crate) fn same_volume(dirs: &crate::paths::DataDirs, a: &Path, b: &Path) -> bool {
    use crate::data_folder::{RealFacts, SystemFacts};
    existing_folder(a).zip(existing_folder(b)).is_some_and(|(a, b)| RealFacts { dirs }.same_volume(a, b) == Some(true))
}

fn existing_folder(folder: &Path) -> Option<&Path> {
    folder.ancestors().map(|p| if p.as_os_str().is_empty() { Path::new(".") } else { p }).find(|p| p.is_dir())
}

pub(crate) fn space(folder: &Path) -> Option<crate::data_folder::Space> {
    match FREE.with(|c| c.get()) {
        Some(free) => free.map(|free| crate::data_folder::Space { free, unit: 4096 }),
        None => existing_folder(folder).and_then(crate::data_folder::space_at),
    }
}
