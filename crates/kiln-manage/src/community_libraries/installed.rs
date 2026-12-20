// SPDX-License-Identifier: MIT
//! Evidence for launcher previews. The host rechecks the assemblies and each
//! operation independently. Never infer support from a profile or mod package.
use super::{LOCAL_API, LOCAL_PIN, Target, qualified_runtime_api};
use crate::bundle::RuntimeManifest;
use crate::install::{InstallReceipt, without_build};
use crate::manifest::RunSide;
use crate::paths::DataDirs;
use crate::semver::SemVersion;
use std::path::Path;

const MARKER: &str = "kiln/host/Kiln.Libraries.json";
pub(crate) const MAX_MARKER_BYTES: u64 = 512;

pub(crate) fn valid_marker(bytes: &[u8]) -> bool {
    #[derive(serde::Deserialize)]
    #[serde(deny_unknown_fields)]
    struct Pin { binding: String }
    // Serde also deserializes a struct from a positional array. The marker must be an object.
    bytes.trim_ascii_start().starts_with(b"{") &&
        serde_json::from_slice::<Pin>(bytes).is_ok_and(|pin| pin.binding == LOCAL_PIN)
}

/// Read-only evidence shared by the profile preview and Doctor. Only a
/// complete successful check constructs a target. An issue grants nothing.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum InstallIssue {
    Off,
    Settings,
    Receipt,
    Side,
    Bundle,
    Binding,
    Files,
}

/// Absence inherits the installed host's default. Malformed settings never enable a package.
pub(crate) fn library_setting(game: &Path) -> Result<Option<bool>, InstallIssue> {
    use InstallIssue::Settings;
    let text = match std::fs::read_to_string(game.join("kiln/kiln.json")) {
        Ok(text) => text,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(_) => return Err(Settings),
    };
    let root = crate::jsonc::parse_tree(text.strip_prefix('\u{feff}').unwrap_or(&text)).map_err(|_| Settings)?;
    if !root.is_object() { return Err(Settings); }
    let Some(mods) = root.get("mods") else { return Ok(None) };
    if !mods.is_object() { return Err(Settings); }
    mods.get("community_libraries").map(|s| s.as_bool().ok_or(Settings)).transpose()
}

impl Target {
    pub(crate) fn installed(dirs: &DataDirs, game: &Path, side: RunSide) -> Option<Self> {
        Self::installation(dirs, game, side).ok()
    }

    pub(crate) fn installation(dirs: &DataDirs, game: &Path, side: RunSide) -> Result<Self, InstallIssue> {
        Self::verified_runtime(dirs, game, side).map(|(target, _)| target)
    }

    /// Keep the product supplying the verified API for the preview's core dependency checks.
    pub(crate) fn verified_runtime(dirs: &DataDirs, game: &Path, side: RunSide) -> Result<(Self, String), InstallIssue> {
        use InstallIssue::*;
        let setting = library_setting(game)?;
        if setting == Some(false) { return Err(Off); }
        let receipt = crate::install::read_receipt(game).map_err(|_| Receipt)?.ok_or(Receipt)?;
        if receipt.format != 1 { return Err(Receipt); }
        if receipt.side != side { return Err(Side); }
        let bundle = crate::bundle::find(dirs, &receipt.runtime.version).map_err(|_| Bundle)?;
        if receipt.runtime.sha256.as_deref().ok_or(Receipt)? != bundle.sha256 { return Err(Bundle); }
        let manifest = crate::bundle::read(&bundle.file).map_err(|_| Bundle)?;
        if !Self::supported(&manifest) || !manifest.files.iter().any(|f| f.path == MARKER) { return Err(Binding); }
        // The 33.7 host (API 0.2.63) required an explicit opt-in, including after a rollback.
        if setting.is_none() && manifest.api.as_deref() == Some(LOCAL_API) { return Err(Off); }
        let target = Self::matching_files(game, &receipt, &manifest).ok_or(Files)?;
        Ok((target, manifest.kiln))
    }

    // The bundle's API only has to be a release that can carry binding 1. The marker pin,
    // receipt and file hashes below prove that this installation actually carries it.
    fn supported(manifest: &RuntimeManifest) -> bool {
        manifest.abi == 1 && manifest.api.as_deref().is_some_and(|api| SemVersion::try_parse(api)
            .is_some_and(|actual| actual.release().to_string() == api && qualified_runtime_api(&actual)))
    }

    fn matching_files(game: &Path, receipt: &InstallReceipt, manifest: &RuntimeManifest) -> Option<Self> {
        let api = manifest.api.as_deref()?;
        if receipt.runtime.version != manifest.version || !Self::supported(manifest) { return None; }
        // The product can advance ahead of the API, but must agree with the runtime in the receipt.
        let product = SemVersion::try_parse(&manifest.kiln)?;
        if product.to_string() != manifest.kiln || without_build(&receipt.runtime.version) != manifest.kiln ||
            product.major != SemVersion::try_parse(api)?.major { return None; }
        let core = [crate::install::CORE, "kiln/host/Kiln.Host.dll", "kiln/host/Kiln.Api.dll", MARKER];
        let services: &[&str] = if product.major == 1 {
            // Both service assemblies ship in 1.x core.
            &["kiln/host/Kiln.Blocks.dll", "kiln/host/Kiln.Hooks.dll"]
        } else { &[] };
        for name in core.into_iter().chain(services.iter().copied()) {
            let mut files = manifest.files.iter().filter(|f| f.path.eq_ignore_ascii_case(name));
            let file = files.next()?;
            let mut records = receipt.files.iter().filter(|f| f.path.eq_ignore_ascii_case(name));
            let record = records.next()?;
            if files.next().is_some() || records.next().is_some() || file.config || record.config ||
                file.path != name || record.path != name || file.component != "core" || file.size == 0 ||
                record.component.as_deref() != Some("core") || record.sha256 != file.sha256 ||
                record.size != Some(file.size) || (name == MARKER && file.size > MAX_MARKER_BYTES) { return None; }
            let path = game.join(name);
            crate::engine_mods::refuse_symlink_path(game, &path).ok()?;
            let metadata = std::fs::metadata(&path).ok()?;
            if !metadata.is_file() || metadata.len() != file.size { return None; }
            if name == MARKER {
                let bytes = std::fs::read(&path).ok()?;
                if crate::hash::sha256_hex(&bytes) != file.sha256 || !valid_marker(&bytes) { return None; }
            } else if crate::hash::sha256_file(&path).ok()?.0 != file.sha256 { return None; }
        }
        // Use the same core version as Runtime. A matching receipt and bundle cannot override
        // a different version in the installed core. Its hash was checked above.
        if product.major == 1 && without_build(&crate::install::core_version(game, Some(receipt), &[])?) != manifest.kiln {
            return None;
        }
        Some(Self { api: api.into(), format: 1, binding: 1 })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{hash, library::TempDir};
    use serde_json::json;
    use std::fs;

    #[cfg(feature = "zip")]
    #[test]
    fn a_real_bundle_and_install_receipt_enable_only_the_selected_game() {
        use crate::{bundle, game::{GameInstall, GameKind, PathMode, Platform}, install, task::NoProgress};
        let temp = TempDir::new(&std::env::temp_dir(), "kiln-local-binding").unwrap();
        let root = temp.path();
        let stage = root.join("stage");
        let game = root.join("game");
        let dirs = DataDirs::at(root.join("data"));
        fs::create_dir_all(stage.join("core/kiln/host")).unwrap();
        fs::create_dir_all(&game).unwrap();
        fs::write(game.join("enshrouded.exe"), b"MZ fixture").unwrap();
        let client = GameInstall {
            id: "library-test".into(), kind: GameKind::Client, path: game.clone(),
            exe: "enshrouded.exe".into(), app_id: crate::CLIENT_APP_ID, library: None,
            platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None,
            steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
        };
        fs::write(stage.join(bundle::MANIFEST), json!({
            "format":1, "kiln":"0.2.0-dev.33.7", "abi":1, "api":LOCAL_API, "dotnet":"10.0.14",
            "components":{"core":{"sides":["server","client"],"default":true}},
            "config":["kiln/kiln.json"]
        }).to_string()).unwrap();
        let proxy = crate::pe::build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"],
            b"KilnProxy/2 0.2.0-dev+libraries\0");
        fs::write(stage.join("core/dinput8.dll"), proxy).unwrap();
        for name in ["kiln/kiln-core.dll", "kiln/host/Kiln.Host.dll", "kiln/host/Kiln.Api.dll"] {
            fs::write(stage.join("core").join(name), name).unwrap();
        }
        fs::write(stage.join("core").join(MARKER), include_bytes!("../../../../managed/Kiln.Host/Kiln.Libraries.json")).unwrap();
        fs::write(stage.join("core/kiln/kiln.json"), "{}").unwrap();
        let zip = bundle::create(&stage, &root.join("out"), &bundle::CreateOptions {
            source_date_epoch: 1_793_793_600, git: "abcdef1".into(),
        }).unwrap();
        let selected = bundle::import(&dirs, &zip).unwrap();
        install::install(&dirs, &client, &selected.file, &install::InstallOptions::default(), &mut NoProgress).unwrap();
        let target = || Target::installed(&dirs, &game, RunSide::Client);
        assert!(target().is_none());
        let issue = || Target::installation(&dirs, &game, RunSide::Client).unwrap_err();
        assert_eq!(issue(), InstallIssue::Off);
        fs::write(game.join("kiln/kiln.json"), r#"{"mods":{"community_libraries":true}}"#).unwrap();
        assert_eq!(target().unwrap().api, LOCAL_API);
        assert_eq!(Target::installation(&dirs, &game, RunSide::Server), Err(InstallIssue::Side));
        // Exercise the actual launch preview and Doctor over an archived drop-in.
        // A healthy receipt alone is insufficient if the selected host later changes.
        use std::io::Write;
        let mods = game.join("kiln/mods");
        fs::create_dir_all(&mods).unwrap();
        let mut zip = zip::ZipWriter::new(fs::File::create(mods.join("clock.kiln")).unwrap());
        let manifest = include_bytes!("../../../../mods/samples/Community/Local/Clockbook/kiln.mod.json");
        for (name, data) in [("kiln.mod.json", &manifest[..]), ("Clockbook.dll", &b"managed fixture"[..])] {
            zip.start_file(name, zip::write::SimpleFileOptions::default()).unwrap();
            zip.write_all(data).unwrap();
        }
        drop(zip.finish().unwrap());
        let mut profile = crate::profile::create(&dirs, "With archive", None).unwrap();
        profile.dropins = vec![crate::manifest::ModKind::Kiln];
        // Only profile rows appear in this preview. The drop-in must satisfy
        // Chime's dependency without becoming a second managed profile row.
        let chime = root.join("chime");
        fs::create_dir(&chime).unwrap();
        fs::write(chime.join("kiln.mod.json"),
            include_bytes!("../../../../mods/samples/Community/Local/Chime/kiln.mod.json")).unwrap();
        fs::write(chime.join("Chime.dll"), b"managed fixture").unwrap();
        let imported = crate::library::import(&dirs, &[chime], &mut NoProgress).unwrap();
        assert_eq!(imported.imported.len(), 1, "{imported:#?}");
        let entry = &imported.imported[0];
        profile.mods.kiln.push(crate::profile::ProfileMod {
            id: entry.id.clone(), version: entry.version.clone(), hash: entry.hash.clone(), enabled: true,
        });
        let preview = || crate::profile::resolve_preview_in(&dirs, &profile, RunSide::Client, Some(&game)).unwrap().kiln;
        let diagnostic = || crate::doctor::scan(&crate::doctor::ScanInput {
            dirs: &dirs, install: &client, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
        }).findings.into_iter().find(|f| f.id == "community-libraries");
        let ready = preview();
        assert_eq!(ready.order, ["chime"], "{:?}", ready.rejected);
        fs::create_dir(mods.join("clockbook")).unwrap();
        fs::write(mods.join("clockbook/kiln.mod.json"), manifest).unwrap();
        fs::write(mods.join("clockbook/Clockbook.dll"), b"managed fixture").unwrap();
        fs::write(mods.join("clockbook/.disabled"), b"").unwrap();
        assert!(preview().rejected.iter().any(|m| m.id == "chime"));
        fs::remove_dir_all(mods.join("clockbook")).unwrap();
        assert!(diagnostic().is_none());
        fs::write(game.join("kiln/host/Kiln.Api.dll"), b"older assembly").unwrap();
        assert!(target().is_none());
        assert_eq!(issue(), InstallIssue::Files);
        assert!(preview().rejected.iter().any(|m| m.id == "chime"));
        assert_eq!(diagnostic().unwrap().args["reason"], "files");
        fs::write(game.join("kiln/host/Kiln.Api.dll"), b"kiln/host/Kiln.Api.dll").unwrap();
        assert!(target().is_some());
        assert_eq!(preview().order, ["chime"]);
        assert!(diagnostic().is_none());
        fs::rename(&selected.file, root.join("retired.zip")).unwrap();
        assert!(target().is_none());
        assert_eq!(issue(), InstallIssue::Bundle);
    }

    #[test]
    fn the_marker_cannot_outlive_the_core_or_either_managed_component() {
        let temp = TempDir::new(&std::env::temp_dir(), "kiln-library-target").unwrap();
        let game = temp.path();
        fs::create_dir_all(game.join("kiln/host")).unwrap();
        let marker = include_bytes!("../../../../managed/Kiln.Host/Kiln.Libraries.json");
        let mut files = Vec::new();
        for name in ["kiln/kiln-core.dll", "kiln/host/Kiln.Host.dll", "kiln/host/Kiln.Api.dll", MARKER] {
            let bytes = if name == MARKER { marker.as_slice() } else { name.as_bytes() };
            fs::write(game.join(name), bytes).unwrap();
            files.push(json!({"path":name,"component":"core","size":bytes.len(),"sha256":hash::sha256_hex(bytes)}));
        }
        let mut receipt: InstallReceipt = serde_json::from_value(json!({
            "format":1,"installId":"test","installed":"lab","side":"server",
            "runtime":{"version":"0.2.0"},"files":files
        })).unwrap();
        let mut manifest: RuntimeManifest = serde_json::from_value(json!({
            "format":1,"kiln":"0.2.0","version":"0.2.0","abi":1,"api":LOCAL_API,"components":{},"files":files
        })).unwrap();
        assert_eq!(Target::matching_files(game, &receipt, &manifest).unwrap().api, LOCAL_API);
        for file in &manifest.files {
            let path = game.join(&file.path);
            let mut bytes = fs::read(&path).unwrap();
            bytes[0] ^= 1;
            fs::write(&path, &bytes).unwrap();
            assert!(Target::matching_files(game, &receipt, &manifest).is_none(), "{}", file.path);
            bytes[0] ^= 1;
            fs::write(&path, bytes).unwrap();
        }
        receipt.files.push(receipt.files[0].clone());
        assert!(Target::matching_files(game, &receipt, &manifest).is_none());
        receipt.files.pop();
        for api in ["0.2.62", "0.2.63-libraries.1", "0.2.64-alpha", "1.0.0-rc.1", "1.0.0+build.7", "1.0", "2.0.0"] {
            manifest.api = Some(api.to_owned());
            assert!(Target::matching_files(game, &receipt, &manifest).is_none(), "{api}");
        }
        manifest.api = Some("0.2.69".into());
        assert_eq!(Target::matching_files(game, &receipt, &manifest).unwrap().api, "0.2.69");
        // A newer product cannot qualify through the old four-file path by declaring a 0.x API.
        for product in ["1.0.0", "2.0.0"] {
            manifest.kiln = product.into();
            manifest.version = format!("{product}+fixture");
            receipt.runtime.version.clone_from(&manifest.version);
            assert!(Target::matching_files(game, &receipt, &manifest).is_none(), "{product} with a 0.x API");
        }
        // Kiln 1.x ships both services in core. The marker and pins alone cannot attest
        // to the files that will actually implement the legacy service references.
        manifest.kiln = "1.4.2".into();
        manifest.version = "1.4.2+fixture".into();
        receipt.runtime.version.clone_from(&manifest.version);
        for name in ["kiln/host/Kiln.Blocks.dll", "kiln/host/Kiln.Hooks.dll"] {
            let bytes = name.as_bytes();
            fs::write(game.join(name), bytes).unwrap();
            let row = json!({"path":name,"component":"core","size":bytes.len(),"sha256":hash::sha256_hex(bytes)});
            manifest.files.push(serde_json::from_value(row.clone()).unwrap());
            receipt.files.push(serde_json::from_value(row).unwrap());
        }
        for api in ["1.0.0", "1.4.2"] {
            manifest.api = Some(api.to_owned());
            assert_eq!(Target::matching_files(game, &receipt, &manifest).unwrap().api, api);
        }
        manifest.api = Some("1.0.0".to_owned());
        manifest.kiln = "1.4.3".into();
        assert!(Target::matching_files(game, &receipt, &manifest).is_none());
        manifest.kiln = "1.4.2".into();
        for file in &manifest.files {
            let path = game.join(&file.path);
            let mut bytes = fs::read(&path).unwrap();
            bytes[0] ^= 1;
            fs::write(&path, &bytes).unwrap();
            assert!(Target::matching_files(game, &receipt, &manifest).is_none(), "1.0.0 {}", file.path);
            bytes[0] ^= 1;
            fs::write(&path, bytes).unwrap();
        }
        let hooks = receipt.files.pop().unwrap();
        assert!(Target::matching_files(game, &receipt, &manifest).is_none());
        receipt.files.push(hooks);
        receipt.runtime.version = "1.0.0".into();
        assert!(Target::matching_files(game, &receipt, &manifest).is_none());
        receipt.runtime.version.clone_from(&manifest.version);
        // Another binding in the marker is refused on 1.x as on 0.x.
        let other = br#"{"binding":"csharp/1/1/1.0.0"}"#;
        fs::write(game.join(MARKER), other).unwrap();
        let entry = manifest.files.iter_mut().find(|f| f.path == MARKER).unwrap();
        entry.size = other.len() as u64;
        entry.sha256 = hash::sha256_hex(other);
        let entry = receipt.files.iter_mut().find(|f| f.path == MARKER).unwrap();
        entry.size = Some(other.len() as u64);
        entry.sha256 = hash::sha256_hex(other);
        assert!(Target::matching_files(game, &receipt, &manifest).is_none());
    }

    #[cfg(feature = "zip")]
    #[test]
    fn installed_api_0264_enables_both_0263_and_game_function_while_0263_flags_0264_in_doctor_and_preview() {
        use crate::{bundle, game::{GameInstall, GameKind, PathMode, Platform}, install, task::NoProgress};
        let orchard_raw = include_str!("../../../../schema/fixtures/libraries/game-functions/orchard.json");
        let harvester_raw = include_str!("../../../../schema/fixtures/libraries/game-functions/harvester.json");
        let market_raw = include_str!("../../../../mods/samples/Community/Local/Market/kiln.mod.json");

        let setup = |api: &str, kiln: &str, core: &str, market_raw: &str, orchard_raw: &str| {
            let temp = TempDir::new(&std::env::temp_dir(), "kiln-gf-installed").unwrap();
            let root = temp.path();
            let stage = root.join("stage");
            let game = root.join("game");
            let dirs = DataDirs::at(root.join("data"));
            fs::create_dir_all(stage.join("core/kiln/host")).unwrap();
            fs::create_dir_all(&game).unwrap();
            fs::write(game.join("enshrouded_server.exe"), b"MZ fixture").unwrap();
            let server = GameInstall {
                id: "gf-server".into(), kind: GameKind::Server, path: game.clone(),
                exe: "enshrouded_server.exe".into(), app_id: crate::SERVER_APP_ID, library: None,
                platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None,
                steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
            };
            fs::write(stage.join(bundle::MANIFEST), json!({
                "format":1, "kiln":kiln, "abi":1, "api":api, "dotnet":"10.0.14",
                "components":{"core":{"sides":["server","client"],"default":true}},
                "config":["kiln/kiln.json"]
            }).to_string()).unwrap();
            let proxy = crate::pe::build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"],
                b"KilnProxy/2 0.2.0-dev+libraries\0");
            fs::write(stage.join("core/dinput8.dll"), proxy).unwrap();
            for name in ["kiln/host/Kiln.Host.dll", "kiln/host/Kiln.Api.dll",
                         "kiln/host/Kiln.Blocks.dll", "kiln/host/Kiln.Hooks.dll"] {
                fs::write(stage.join("core").join(name), name).unwrap();
            }
            fs::write(stage.join("core").join(install::CORE), format!("{}{core}\0", crate::pe::CORE_MARKER)).unwrap();
            fs::write(stage.join("core").join(MARKER), include_bytes!("../../../../managed/Kiln.Host/Kiln.Libraries.json")).unwrap();
            fs::write(stage.join("core/kiln/kiln.json"), r#"{"mods":{"community_libraries":true}}"#).unwrap();
            let zip = bundle::create(&stage, &root.join("out"), &bundle::CreateOptions {
                source_date_epoch: 1_793_793_600, git: "abcdef2".into(),
            }).unwrap();
            let selected = bundle::import(&dirs, &zip).unwrap();
            install::install(&dirs, &server, &selected.file, &install::InstallOptions::default(), &mut NoProgress).unwrap();
            fs::write(game.join("kiln/kiln.json"), r#"{"mods":{"community_libraries":true}}"#).unwrap();

            let mut profile = crate::profile::create(&dirs, "Server GF", None).unwrap();
            for (folder, raw, dll) in [
                ("market", market_raw, "Market.dll"),
                ("orchard", orchard_raw, "Orchard.dll"),
                ("harvester", harvester_raw, "Harvester.dll"),
            ] {
                let src = root.join(folder);
                fs::create_dir(&src).unwrap();
                fs::write(src.join("kiln.mod.json"), raw).unwrap();
                fs::write(src.join(dll), b"managed fixture").unwrap();
                let imported = crate::library::import(&dirs, &[src], &mut NoProgress).unwrap();
                let entry = &imported.imported[0];
                profile.mods.kiln.push(crate::profile::ProfileMod {
                    id: entry.id.clone(), version: entry.version.clone(), hash: entry.hash.clone(), enabled: true,
                });
                let drop_dir = game.join("kiln/mods").join(folder);
                fs::create_dir_all(&drop_dir).unwrap();
                fs::write(drop_dir.join("kiln.mod.json"), raw).unwrap();
                fs::write(drop_dir.join(dll), b"managed fixture").unwrap();
            }
            (temp, dirs, game, server, profile)
        };

        // 0.2.64 installed runtime admits both 0.2.63 (market) and 0.2.64 gameFunction (orchard, harvester) with clean Doctor.
        let (_t64, dirs64, game64, server64, profile64) = setup("0.2.64", "0.2.0-dev.33.8", "0.2.0-dev.33.8", market_raw, orchard_raw);
        assert_eq!(Target::installed(&dirs64, &game64, RunSide::Server).unwrap().api, "0.2.64");
        let settings = game64.join("kiln/kiln.json");
        fs::write(&settings, r#"{"mods":{"community_libraries":false}}"#).unwrap();
        assert_eq!(Target::installation(&dirs64, &game64, RunSide::Server), Err(InstallIssue::Off));
        fs::write(&settings, r#"{"mods":{"community_libraries":1}}"#).unwrap();
        assert_eq!(Target::installation(&dirs64, &game64, RunSide::Server), Err(InstallIssue::Settings));
        for text in ["{}", r#"{"mods":{}}"#, r#"{"mods":{"hosted":true}}"#] {
            fs::write(&settings, text).unwrap();
            assert!(Target::installed(&dirs64, &game64, RunSide::Server).is_some());
        }
        fs::remove_file(&settings).unwrap();
        assert!(Target::installed(&dirs64, &game64, RunSide::Server).is_some());
        let preview64 = crate::profile::resolve_preview_in(&dirs64, &profile64, RunSide::Server, Some(&game64)).unwrap().kiln;
        assert_eq!(preview64.order, ["market", "orchard", "harvester"], "{:?}", preview64.rejected);
        let findings64: Vec<_> = crate::doctor::scan(&crate::doctor::ScanInput {
            dirs: &dirs64, install: &server64, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
        }).findings.into_iter().filter(|f| f.id.starts_with("community-libraries")).collect();
        assert!(findings64.is_empty(), "{findings64:#?}");

        // 0.2.63 installed runtime still admits 0.2.63 (market), refuses 0.2.64 gameFunction in preview,
        // and Doctor reports community-libraries reason="api" naming only the 0.2.64 mods.
        let (_t63, dirs63, game63, server63, profile63) = setup("0.2.63", "0.2.0-dev.33.7", "0.2.0-dev.33.7", market_raw, orchard_raw);
        assert_eq!(Target::installed(&dirs63, &game63, RunSide::Server).unwrap().api, "0.2.63");
        let preview63 = crate::profile::resolve_preview_in(&dirs63, &profile63, RunSide::Server, Some(&game63)).unwrap().kiln;
        assert_eq!(preview63.order, ["market"]);
        assert!(preview63.rejected.iter().any(|r| r.id == "orchard"));
        assert!(preview63.rejected.iter().any(|r| r.id == "harvester"));
        let finding63 = crate::doctor::scan(&crate::doctor::ScanInput {
            dirs: &dirs63, install: &server63, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
        }).findings.into_iter().find(|f| f.id == "community-libraries").expect("0.2.63 runtime must warn on 0.2.64 mods");
        assert_eq!(finding63.args["reason"], "api");
        assert_eq!(finding63.args["mods"], "harvester, orchard");

        // The receipt, bundle and all six hashes can agree while the actual core reports a different product.
        let (_mixed, dirs, game, _server, profile) = setup("1.0.0", "1.4.2", "1.4.1", market_raw, orchard_raw);
        let preview = crate::profile::resolve_preview_in(&dirs, &profile, RunSide::Server, Some(&game)).unwrap();
        assert!(preview.kiln.order.is_empty(), "{:?}", preview.kiln.order);
        assert_eq!(Target::installation(&dirs, &game, RunSide::Server), Err(InstallIssue::Files));

        // A verified library preview must check the core dependency against the product
        // that supplies this API, even when the launcher has a different version.
        let market = market_raw.replacen('{', r#"{"dependencies":{"kiln":"=1.4.2"},"#, 1);
        let orchard = orchard_raw.replacen('{', r#"{"dependencies":{"kiln":"^0.2"},"#, 1);
        let (_t, dirs, game, _server, profile) = setup("1.0.0", "1.4.2", "1.4.2", &market, &orchard);
        let preview = crate::profile::resolve_preview_in(&dirs, &profile, RunSide::Server, Some(&game)).unwrap().kiln;
        assert_eq!(preview.order, ["market"], "{:?}", preview.rejected);
        assert!(preview.rejected.iter().any(|r| r.id == "orchard" && r.reason.contains("needs Kiln ^0.2; this is Kiln 1.4.2")));
        assert!(preview.rejected.iter().any(|r| r.id == "harvester"));
    }

    #[cfg(feature = "zip")]
    #[test]
    fn duplicate_dropin_with_older_api_cannot_hide_0264_api_requirement_in_doctor() {
        use crate::{bundle, game::{GameInstall, GameKind, PathMode, Platform}, install, task::NoProgress};
        let orchard_raw = include_str!("../../../../schema/fixtures/libraries/game-functions/orchard.json");
        let older_same_id = include_str!("../../../../mods/samples/Community/Local/Market/kiln.mod.json")
            .replace("\"id\": \"market\"", "\"id\": \"orchard\"")
            .replace("\"id\":\"market\"", "\"id\":\"orchard\"")
            .replace("Market.dll", "Orchard.dll");
        assert!(crate::manifest::parse_kiln(&older_same_id).is_ok());

        let temp = TempDir::new(&std::env::temp_dir(), "kiln-gf-dup-doctor").unwrap();
        let root = temp.path();
        let stage = root.join("stage");
        let game = root.join("game");
        let dirs = DataDirs::at(root.join("data"));
        fs::create_dir_all(stage.join("core/kiln/host")).unwrap();
        fs::create_dir_all(&game).unwrap();
        fs::write(game.join("enshrouded_server.exe"), b"MZ fixture").unwrap();
        let server = GameInstall {
            id: "gf-dup-server".into(), kind: GameKind::Server, path: game.clone(),
            exe: "enshrouded_server.exe".into(), app_id: crate::SERVER_APP_ID, library: None,
            platform: Platform::Proton, prefix: None, build_id: None, exe_sha256: None,
            steam_flavor: None, path_mode: PathMode::Copy, source: "manual".into(),
        };
        fs::write(stage.join(bundle::MANIFEST), json!({
            "format":1, "kiln":"0.2.0-dev.33.7", "abi":1, "api":LOCAL_API, "dotnet":"10.0.14",
            "components":{"core":{"sides":["server","client"],"default":true}},
            "config":["kiln/kiln.json"]
        }).to_string()).unwrap();
        let proxy = crate::pe::build_test_dll(&["DirectInput8Create", "GetdfDIJoystick", "KilnProxyInfo"],
            b"KilnProxy/2 0.2.0-dev+libraries\0");
        fs::write(stage.join("core/dinput8.dll"), proxy).unwrap();
        for name in ["kiln/kiln-core.dll", "kiln/host/Kiln.Host.dll", "kiln/host/Kiln.Api.dll"] {
            fs::write(stage.join("core").join(name), name).unwrap();
        }
        fs::write(stage.join("core").join(MARKER), include_bytes!("../../../../managed/Kiln.Host/Kiln.Libraries.json")).unwrap();
        fs::write(stage.join("core/kiln/kiln.json"), r#"{"mods":{"community_libraries":true}}"#).unwrap();
        let zip = bundle::create(&stage, &root.join("out"), &bundle::CreateOptions {
            source_date_epoch: 1_793_793_600, git: "abcdef3".into(),
        }).unwrap();
        let selected = bundle::import(&dirs, &zip).unwrap();
        install::install(&dirs, &server, &selected.file, &install::InstallOptions::default(), &mut NoProgress).unwrap();
        fs::write(game.join("kiln/kiln.json"), r#"{"mods":{"community_libraries":true}}"#).unwrap();

        // First folder requires 0.2.64 (gameFunction); a later duplicate folder for the same id uses 0.2.63.
        for (folder, raw) in [("a-orchard", orchard_raw), ("z-orchard", &older_same_id)] {
            let drop_dir = game.join("kiln/mods").join(folder);
            fs::create_dir_all(&drop_dir).unwrap();
            fs::write(drop_dir.join("kiln.mod.json"), raw).unwrap();
            fs::write(drop_dir.join("Orchard.dll"), b"managed fixture").unwrap();
        }

        let finding = crate::doctor::scan(&crate::doctor::ScanInput {
            dirs: &dirs, install: &server, roots: Some(&[]), install_state: None, steam_prefers_system32: None,
        }).findings.into_iter().find(|f| f.id == "community-libraries")
            .expect("0.2.63 runtime must report api mismatch even when a later duplicate folder uses 0.2.63");
        assert_eq!(finding.args["reason"], "api");
        assert_eq!(finding.args["mods"], "orchard");
    }
}
