// Build script: Tauri's codegen, the git commit for app_info, and the schema fixtures the
// `--selftest` mode embeds (resolver parity cases and Steam VDF samples from ../../schema/fixtures).
use std::fmt::Write as _;
use std::path::Path;
#[path = "../../crates/kiln-manage/src/nexus/oauth/registration.rs"]
mod oauth_registration;

/// The channel and beta number a build is made for (docs/kiln/launcher/releasing.md, "Test builds"):
/// `KILN_LAUNCHER_CHANNEL` (empty or unset: the channel follows the version; `stable`, `dev` or `beta`) and, for `beta`
/// only, `KILN_LAUNCHER_BETA` (the beta number, 1 or more). Baked into the binary as `KILN_LAUNCHER_BUILD_CHANNEL` and
/// `KILN_LAUNCHER_BUILD_BETA` (selfupdate/feed.rs reads them with `env!`). Anything else stops the build.
fn bake_channel() {
    for name in ["KILN_LAUNCHER_CHANNEL", "KILN_LAUNCHER_BETA"] {
        println!("cargo:rerun-if-env-changed={name}");
    }
    let channel = std::env::var("KILN_LAUNCHER_CHANNEL").unwrap_or_default();
    let beta = std::env::var("KILN_LAUNCHER_BETA").unwrap_or_default();
    let channel = channel.trim();
    let beta = beta.trim();
    if !matches!(channel, "" | "stable" | "dev" | "beta") {
        panic!("KILN_LAUNCHER_CHANNEL must be empty, stable, dev or beta, not {channel:?}");
    }
    match (channel, beta) {
        ("beta", b) if !b.is_empty() && !b.starts_with('0') && b.len() <= 9 && b.bytes().all(|c| c.is_ascii_digit()) => {}
        ("beta", b) => panic!("KILN_LAUNCHER_CHANNEL=beta needs KILN_LAUNCHER_BETA, the beta number (1, 2, ...), not {b:?}"),
        (_, "") => {}
        (c, b) => panic!("KILN_LAUNCHER_BETA={b} is only for KILN_LAUNCHER_CHANNEL=beta (it is {c:?})"),
    }
    println!("cargo:rerun-if-env-changed=KILN_LAUNCHER_BASE_RELEASE");
    let base = std::env::var("KILN_LAUNCHER_BASE_RELEASE").unwrap_or_default();
    if !base.is_empty() {
        let floor = semver::Version::parse(&base).expect("KILN_LAUNCHER_BASE_RELEASE must be a version");
        // The version this build is made as: a release build passes it to Tauri as a config override
        // (tools/launcher/build-linux.sh --version V, TAURI_CONFIG {"version": V}); the crate's own version is the
        // tree's placeholder (0.2.0-dev), which sorts below every release.
        println!("cargo:rerun-if-env-changed=TAURI_CONFIG");
        let current = std::env::var("TAURI_CONFIG")
            .ok()
            .and_then(|s| serde_json::from_str::<serde_json::Value>(&s).ok())
            .and_then(|c| c.get("version").and_then(|v| v.as_str()).map(str::to_owned))
            .unwrap_or_else(|| env!("CARGO_PKG_VERSION").to_owned());
        let current = semver::Version::parse(&current).unwrap_or_else(|e| panic!("this build's version {current:?} is not a version: {e}"));
        assert!(
            floor.build.is_empty() && !floor.pre.as_str().contains("beta") && floor.cmp_precedence(&current).is_lt(),
            "KILN_LAUNCHER_BASE_RELEASE={base} must be a release that precedes this test build's version {current}"
        );
    }
    println!("cargo:rustc-env=KILN_LAUNCHER_BUILD_BASE_RELEASE={base}");
    println!("cargo:rustc-env=KILN_LAUNCHER_BUILD_CHANNEL={channel}");
    println!("cargo:rustc-env=KILN_LAUNCHER_BUILD_BETA={beta}");
}

/// `STABLE_RELEASED` of the page (launcher/src/api/channel.ts) as `KILN_STABLE_RELEASED`, so the backend's one-time move of
/// the stored channel (src/channel_move.rs) flips with the same line.
fn bake_stable_released() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../src/api/channel.ts");
    println!("cargo:rerun-if-changed={}", path.display());
    let text = std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("{}: {e}", path.display()));
    let value = text.lines()
        .find_map(|l| l.strip_prefix("export const STABLE_RELEASED"))
        .and_then(|rest| rest.split_once('='))
        .map(|(_, v)| v.trim().trim_end_matches(';'));
    match value {
        Some(v @ ("true" | "false")) => println!("cargo:rustc-env=KILN_STABLE_RELEASED={v}"),
        other => panic!("{}: no `export const STABLE_RELEASED = true|false;` line (found {other:?})", path.display()),
    }
}

/// The pin of the runtime this launcher downloads (feature `runtime-fetch`): `KILN_LAUNCHER_RUNTIME_PIN` is the path of
/// the release's `kiln-runtime-pin.json` (tools/release, kiln_manage::runtime_pack), baked as it is for src/pair.rs. It
/// must be this very build's: the same Kiln version, and the same test build. Without it the launcher has no runtime of
/// its own to download (a developer's build); a release build stops, so a launcher never ships without knowing its
/// runtime. A build without the feature takes no pin.
fn bake_runtime_pin(config: &serde_json::Value) {
    println!("cargo:rerun-if-env-changed=KILN_LAUNCHER_RUNTIME_PIN");
    let path = std::env::var("KILN_LAUNCHER_RUNTIME_PIN").unwrap_or_default();
    if std::env::var_os("CARGO_FEATURE_RUNTIME_FETCH").is_none() {
        assert!(path.is_empty(), "KILN_LAUNCHER_RUNTIME_PIN is for a launcher that downloads its runtime; this build has no runtime-fetch feature and ships it");
        return;
    }
    let mut text = String::new();
    if path.is_empty() {
        assert!(std::env::var_os("KILN_RELEASE_BUILD").is_none(), "a release build of the direct launcher needs KILN_LAUNCHER_RUNTIME_PIN, the release's kiln-runtime-pin.json");
    } else {
        println!("cargo:rerun-if-changed={path}");
        text = std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("KILN_LAUNCHER_RUNTIME_PIN {path}: {e}"));
        let pin: serde_json::Value = serde_json::from_str(&text).unwrap_or_else(|e| panic!("KILN_LAUNCHER_RUNTIME_PIN {path}: {e}"));
        let version = config.get("version").and_then(|v| v.as_str()).unwrap_or(env!("CARGO_PKG_VERSION"));
        let beta = std::env::var("KILN_LAUNCHER_BETA").unwrap_or_default();
        let release = if beta.trim().is_empty() { version.to_owned() } else { format!("{version}-beta.{}", beta.trim()) };
        let (has_release, runtime) = (pin["release"].as_str().unwrap_or_default(), pin["version"].as_str().unwrap_or_default());
        assert!(
            has_release == release && runtime.split('+').next() == Some(version),
            "the runtime pin {path} is of release {has_release:?} with runtime {runtime:?}; this launcher is {release}"
        );
        let carried = config["bundle"]["resources"].as_object().is_some_and(|r| r.values().any(|v| v.as_str().is_some_and(|v| v.starts_with("runtime/"))));
        assert!(!carried, "this launcher downloads its runtime (KILN_LAUNCHER_RUNTIME_PIN) and must not ship one too (--runtime none)");
    }
    std::fs::write(Path::new(&std::env::var("OUT_DIR").unwrap()).join("kiln-runtime-pin.json"), text).unwrap();
}

fn main() {
    for name in ["KILN_NEXUS_ENABLED", "KILN_RELEASE_BUILD", "KILN_NEXUS_OAUTH_CLIENT_ID", "KILN_NEXUS_OAUTH_REDIRECT_URI"] {
        println!("cargo:rerun-if-env-changed={name}");
    }
    println!("cargo:rerun-if-changed=../../crates/kiln-manage/src/nexus/oauth/registration.rs");
    let client_id = std::env::var("KILN_NEXUS_OAUTH_CLIENT_ID").ok();
    let redirect_uri = std::env::var("KILN_NEXUS_OAUTH_REDIRECT_URI").ok();
    oauth_registration::preflight(std::env::var_os("KILN_RELEASE_BUILD").is_some(), std::env::var("KILN_NEXUS_ENABLED").ok().as_deref(), client_id.as_deref(), redirect_uri.as_deref())
        .unwrap_or_else(|reason| panic!("Nexus OAuth release preflight: {reason}"));
    // Plain `cargo build --no-default-features` must be safe too; do not rely on the packaging wrapper to remove
    // the updater key. Both tauri-build and generate_context! read this same final RFC 7396 merge patch.
    println!("cargo:rerun-if-changed=tauri.nexus.conf.json");
    let mut config: serde_json::Value = std::env::var("TAURI_CONFIG")
        .map(|s| serde_json::from_str(&s).expect("TAURI_CONFIG must be JSON"))
        .unwrap_or_else(|_| serde_json::json!({}));
    if std::env::var_os("CARGO_FEATURE_SELF_UPDATE").is_none() {
        config["plugins"]["updater"] = serde_json::Value::Null;
        config["bundle"]["createUpdaterArtifacts"] = false.into();
        let patch = serde_json::to_string(&config).unwrap();
        // This build script is single threaded; no threads or subprocesses have been started yet.
        unsafe { std::env::set_var("TAURI_CONFIG", &patch); }
        println!("cargo:rustc-env=TAURI_CONFIG={patch}");
    } else if config.get("plugins").and_then(|p| p.get("updater")).is_some_and(|v| v.is_null()) {
        panic!("The Nexus Tauri config requires --no-default-features and no self-update feature");
    }
    bake_channel();
    bake_stable_released();
    bake_runtime_pin(&config);
    let repo = Path::new(env!("CARGO_MANIFEST_DIR")).join("../..");
    // KILN_GIT names the commit when there is no .git (a release builds from a `git archive` export)
    let commit = std::env::var("KILN_GIT").ok().filter(|c| !c.trim().is_empty()).unwrap_or_else(|| {
        std::process::Command::new("git")
            .args(["-C", &repo.display().to_string(), "rev-parse", "--short=7", "HEAD"])
            .output()
            .ok()
            .filter(|o| o.status.success())
            .map(|o| String::from_utf8_lossy(&o.stdout).trim().to_string())
            .unwrap_or_default()
    });
    println!("cargo:rustc-env=KILN_GIT_COMMIT={commit}");
    println!("cargo:rerun-if-env-changed=KILN_GIT");
    println!("cargo:rerun-if-changed=../../.git/HEAD");

    let mut out = String::from("// generated by build.rs\n");
    for (name, dir) in [("RESOLVER_FIXTURES", "schema/fixtures/resolver"), ("VDF_FIXTURES", "schema/fixtures/vdf")] {
        let d = repo.join(dir);
        println!("cargo:rerun-if-changed={}", d.display());
        let mut files: Vec<_> = std::fs::read_dir(&d).map(|r| r.flatten().map(|e| e.path()).collect()).unwrap_or_default();
        files.sort();
        writeln!(out, "pub const {name}: &[(&str, &str)] = &[").unwrap();
        for f in files.iter().filter(|f| f.is_file()) {
            let abs = std::fs::canonicalize(f).unwrap();
            writeln!(out, "    ({:?}, include_str!({:?})),", f.file_name().unwrap().to_string_lossy(), abs.display().to_string()).unwrap();
        }
        writeln!(out, "];").unwrap();
    }
    std::fs::write(Path::new(&std::env::var("OUT_DIR").unwrap()).join("fixtures.rs"), out).unwrap();

    let mut attributes = tauri_build::Attributes::new();
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        attributes = attributes.windows_attributes(tauri_build::WindowsAttributes::new_without_app_manifest());
        embed_app_manifest();
    }
    if let Err(error) = tauri_build::try_build(attributes) {
        panic!("tauri-build: {error:#}");
    }
}

/// The Windows application manifest (windows/app.manifest: Tauri's default, Common Controls v6) in every executable the
/// package links: the launcher and its test binaries. tauri-build links it into the launcher only (`rustc-link-arg-bins`),
/// so the lib's test exe had none, loaded the system's Common Controls v5 and stopped before main with
/// STATUS_ENTRYPOINT_NOT_FOUND (0xc0000139; TaskDialogIndirect and friends are v6 only). The launcher's own manifest is
/// unchanged: resource 1 of type 24 (RT_MANIFEST), now from this .rc instead of tauri-build's. app.manifest stores the
/// resource bytes, including Tauri's space-padded, concatenated XML lines (no newline), not the pretty-printed source;
/// launcher/unit/windows-manifest.test.ts guards that byte-for-byte match.
fn embed_app_manifest() {
    let manifest = Path::new(env!("CARGO_MANIFEST_DIR")).join("windows").join("app.manifest");
    println!("cargo:rerun-if-changed={}", manifest.display());
    let path = manifest.display().to_string().replace('\\', "\\\\").replace('"', "\"\"");
    let rc = Path::new(&std::env::var("OUT_DIR").unwrap()).join("kiln-app-manifest.rc");
    std::fs::write(&rc, format!("#pragma code_page(65001)\n1 24 \"{path}\"\n")).unwrap();
    embed_resource::compile_for_everything(&rc, embed_resource::NONE)
        .manifest_required()
        .unwrap_or_else(|e| panic!("the Windows application manifest: {e}"));
}
