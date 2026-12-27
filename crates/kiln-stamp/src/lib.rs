// SPDX-License-Identifier: MIT
//! `kiln_stamp::version!()`: the version a program says, as a text in the program's own main file.
//!
//! The libraries never hold the version: `kiln_manage::version()` gives what the program handed over at its start
//! (`kiln_manage::buildinfo`). So a new version number compiles the few lines of each program's main.rs and links
//! it, and no library is compiled again. A build script cannot do that: when it runs again, cargo compiles its package's
//! library and all that depends on it.
use std::path::Path;

use proc_macro::TokenStream;

/// The rule, with its cases (kiln-manage's file: a checkout's cook tools say their version with it too).
#[path = "../../kiln-manage/build_version.rs"]
mod build_version;

/// The repository's files the version comes from, from the package of the program (`crates/kiln-cli`,
/// `runner/kilnctl`, `launcher/src-tauri`: each two folders below the repository's root).
const VERSION_FILE: &str = "../../VERSION";
const VERSIONS_PAGE: &str = "../../agent/skills/kiln-modding/references/versions.md";

/// The version of this build as a `&'static str` (`build_version::stamp`). The program is compiled again when VERSION or
/// versions.md changes.
#[proc_macro]
pub fn version(input: TokenStream) -> TokenStream {
    if !input.is_empty() {
        return error("kiln_stamp::version!() takes no arguments");
    }
    let Some(package) = std::env::var_os("CARGO_MANIFEST_DIR") else {
        return error("kiln_stamp::version!() needs cargo: CARGO_MANIFEST_DIR is not set");
    };
    let (version_file, versions_page) = (Path::new(&package).join(VERSION_FILE), Path::new(&package).join(VERSIONS_PAGE));
    let read = |p: &Path| std::fs::read_to_string(p).unwrap_or_default();
    let (version, page) = (read(&version_file), read(&versions_page));
    if let Some(w) = build_version::warning(&version, &page) {
        eprintln!("warning: the version of this build: {w}");
    }
    let stamp = build_version::stamp(&version, &page, env!("CARGO_PKG_VERSION"));
    // An unused `const _` puts nothing into the program: it only makes the compiler name the file as one it read.
    let tracked: String = [&version_file, &versions_page].iter().filter(|p| p.is_file())
        .map(|p| format!("const _: &[u8] = ::core::include_bytes!({:?});", p.display().to_string())).collect();
    format!("{{ {tracked} {stamp:?} }}").parse().expect("the version's expression")
}

fn error(what: &str) -> TokenStream {
    format!("::core::compile_error!({what:?})").parse().expect("compile_error")
}
