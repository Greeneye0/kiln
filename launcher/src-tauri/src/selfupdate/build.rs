// Build script of the self-update crate: the Windows manifest for its test binary, as the library's (../build.rs).
use std::path::Path;
#[path = "../../windows/manifest.rs"]
mod manifest;

fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    println!("cargo:rerun-if-changed=../../windows/manifest.rs");
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        manifest::embed(&Path::new(env!("CARGO_MANIFEST_DIR")).join("../../windows/app.manifest"));
    }
}
