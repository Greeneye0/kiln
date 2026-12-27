// SPDX-License-Identifier: MIT
//! This Kiln's version: a release's own (0.2.0-dev.31.1), a local build's `<current release>.local`, never the tree's
//! placeholder (0.2.0-dev). Mod and modpack `kiln` ranges are checked against it.
//!
//! The library does not hold it: each program (`kiln`, `kilnctl`, the launcher) carries it in its main,
//! `kiln_stamp::version!()`, and hands it to its own library's first call, which passes it to [`set`]. So a new version
//! number compiles the programs' main files and no library, and a main that leaves it out does not compile. Everything else
//! reads [`version`].
//!
//! A read before that is a mistake in the program and stops it with a message: a version that is missing or empty must
//! never reach a player, a file or a server. A test executable has no such main; there (feature `test-version`, which
//! only dev-dependencies switch on) [`version`] reads the tree's VERSION itself, by the same rule. The programs that
//! tests start are held to the rule as in a release.
use std::sync::OnceLock;

#[path = "../build_version.rs"]
pub(crate) mod build_version;

static PROGRAM: Stamp = Stamp(OnceLock::new());

/// Hands over the version this program was built with: once, before anything else. For the first call a program's main makes
/// (`kiln_cli::main`, `kilnctl_lib::main`, the launcher's `program::set`), which takes the version as an argument.
pub fn set(version: &'static str) {
    PROGRAM.set(version);
}

/// This Kiln's version.
pub fn version() -> &'static str {
    match PROGRAM.get() {
        Some(v) => v,
        None => unset(),
    }
}

struct Stamp(OnceLock<&'static str>);

impl Stamp {
    fn set(&self, version: &'static str) {
        assert!(!version.is_empty() && !version.contains(char::is_whitespace),
            "Kiln's version: this program was built with {version:?}, which is no version. Its main must hand over kiln_stamp::version!()");
        if self.0.set(version).is_err() {
            panic!("Kiln's version: kiln_manage::buildinfo::set was called twice. A program hands it over once, first thing in its main");
        }
    }

    fn get(&self) -> Option<&'static str> {
        self.0.get().copied()
    }
}

#[cfg(not(any(test, feature = "test-version")))]
fn unset() -> &'static str {
    too_early()
}

#[cfg(any(test, feature = "test-version"))]
fn unset() -> &'static str {
    if !in_test_executable(std::env::current_exe().ok().as_deref()) {
        too_early();
    }
    static TREE: OnceLock<String> = OnceLock::new();
    TREE.get_or_init(|| {
        let read = |rel: &str| {
            let p = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../..").join(rel);
            std::fs::read_to_string(&p).unwrap_or_else(|e| panic!("Kiln's version for a test: {}: {e}", p.display()))
        };
        build_version::stamp(&read("VERSION"), &read("agent/skills/kiln-modding/references/versions.md"), env!("CARGO_PKG_VERSION"))
    })
}

/// Cargo puts test executables into `<profile>/deps/`, and since 1.101 into `<profile>/build/<package>/<hash>/out/` with that
/// hash at the end of their name. The programs they start lie in `<profile>/` itself.
#[cfg(any(test, feature = "test-version"))]
fn in_test_executable(exe: Option<&std::path::Path>) -> bool {
    let name = |p: &std::path::Path| p.file_name().and_then(|n| n.to_str()).map(str::to_owned);
    let Some((exe, folder)) = exe.and_then(|e| Some((e, e.parent()?))) else { return false };
    match name(folder).as_deref() {
        Some("deps") => true,
        Some("out") => folder.parent().and_then(name).zip(exe.file_stem().and_then(|n| n.to_str()))
            .is_some_and(|(hash, stem)| stem.strip_suffix(hash.as_str()).is_some_and(|s| s.ends_with('-'))),
        _ => false,
    }
}

#[cold]
fn too_early() -> ! {
    panic!("Kiln's version was read before this program handed it over: kiln_stamp::version!() goes into the first call of its main (kiln_manage::buildinfo)")
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::Path;

    fn message(f: impl FnOnce() + std::panic::UnwindSafe) -> String {
        let e = std::panic::catch_unwind(f).expect_err("this must stop the program");
        e.downcast_ref::<String>().cloned().or_else(|| e.downcast_ref::<&str>().map(|s| (*s).to_owned())).unwrap()
    }

    #[test]
    fn a_program_sets_its_version_once() {
        let s = Stamp(OnceLock::new());
        assert_eq!(s.get(), None);
        s.set("0.2.0-dev.33.33");
        assert_eq!(s.get(), Some("0.2.0-dev.33.33"));
        assert!(message(|| s.set("0.2.0-dev.33.34")).contains("called twice"));
        assert_eq!(s.get(), Some("0.2.0-dev.33.33"), "a second call changes nothing");
    }

    #[test]
    fn an_empty_version_is_refused() {
        for bad in ["", " ", "0.2.0 dev", "0.2.0\n"] {
            let s = Stamp(OnceLock::new());
            assert!(message(|| s.set(bad)).contains("is no version"), "{bad:?}");
            assert_eq!(s.get(), None);
        }
    }

    #[test]
    fn a_read_before_the_program_set_it_stops_it() {
        assert!(message(|| { too_early(); }).contains("the first call of its main"));
    }

    /// Only the executables `cargo test` makes read the tree's VERSION; a program a test starts must have set its own.
    #[test]
    fn only_a_test_executable_may_read_the_trees_version() {
        for test in ["/w/target/debug/deps/contracts-0a1b2c3d", "/b/debug/build/kiln-manage/0a1b2c3d/out/contracts-0a1b2c3d",
            "/b/debug/build/kiln-manage/0a1b2c3d/out/contracts-0a1b2c3d.exe"] {
            assert!(in_test_executable(Some(Path::new(test))), "{test}");
        }
        for program in ["/w/target/debug/kiln", "/w/target/release/kilnctl", "/opt/kiln/kiln-launcher", "kiln",
            "/b/debug/build/kilnctl/0a1b2c3d/out/kilnctl", "/home/me/out/kiln-launcher"] {
            assert!(!in_test_executable(Some(Path::new(program))), "{program}");
        }
        assert!(!in_test_executable(None));
        // this executable is one, so the version below comes from the tree
        let read = |rel: &str| std::fs::read_to_string(Path::new(env!("CARGO_MANIFEST_DIR")).join("../..").join(rel)).unwrap();
        assert_eq!(version(), build_version::stamp(&read("VERSION"), &read("agent/skills/kiln-modding/references/versions.md"), env!("CARGO_PKG_VERSION")));
    }
}
