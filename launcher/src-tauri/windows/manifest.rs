//! The Windows application manifest, for the build scripts of the launcher's packages (../build.rs, ../src/build.rs,
//! ../src/selfupdate/build.rs).

use std::path::Path;

/// The application manifest (app.manifest: Tauri's default, Common Controls v6) in every executable the package links: the
/// launcher and the test binaries. tauri-build links it into the launcher only (`rustc-link-arg-bins`),
/// so the lib's test exe had none, loaded the system's Common Controls v5 and stopped before main with
/// STATUS_ENTRYPOINT_NOT_FOUND (0xc0000139; TaskDialogIndirect and friends are v6 only). The launcher's own manifest is
/// unchanged: resource 1 of type 24 (RT_MANIFEST), now from this .rc instead of tauri-build's. app.manifest stores the
/// resource bytes, including Tauri's space-padded, concatenated XML lines (no newline), not the pretty-printed source;
/// launcher/unit/windows-manifest.test.ts guards that byte-for-byte match.
pub fn embed(manifest: &Path) {
    println!("cargo:rerun-if-changed={}", manifest.display());
    let path = manifest.display().to_string().replace('\\', "\\\\").replace('"', "\"\"");
    let rc = Path::new(&std::env::var("OUT_DIR").unwrap()).join("kiln-app-manifest.rc");
    std::fs::write(&rc, format!("#pragma code_page(65001)\n1 24 \"{path}\"\n")).unwrap();
    embed_resource::compile_for_everything(&rc, embed_resource::NONE)
        .manifest_required()
        .unwrap_or_else(|e| panic!("the Windows application manifest: {e}"));
}
