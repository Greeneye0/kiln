// SPDX-License-Identifier: MIT
//! Evidence for launcher previews. The host rechecks the assemblies and each
//! operation independently. Never infer support from a profile or mod package.
use super::{LOCAL_API, LOCAL_PIN, Target};
use crate::bundle::RuntimeManifest;
use crate::install::InstallReceipt;
use crate::manifest::RunSide;
use crate::paths::DataDirs;
use crate::semver::SemVersion;
use std::path::Path;

const MARKER: &str = "kiln/host/Kiln.Libraries.json";

impl Target {
    pub(crate) fn installed(dirs: &DataDirs, game: &Path, side: RunSide) -> Option<Self> {
        let text = std::fs::read_to_string(game.join("kiln/kiln.json")).ok()?;
        let settings = crate::jsonc::parse_tree(&text).ok()?;
        if !settings.get("mods")?.get("community_libraries")?.as_bool()? { return None; }
        let receipt = crate::install::read_receipt(game).ok()??;
        if receipt.side != side || receipt.format != 1 { return None; }
        let bundle = crate::bundle::find(dirs, &receipt.runtime.version).ok()?;
        if receipt.runtime.sha256.as_deref()? != bundle.sha256 { return None; }
        let manifest = crate::bundle::read(&bundle.file).ok()?;
        Self::matching_files(game, &receipt, &manifest)
    }

    fn matching_files(game: &Path, receipt: &InstallReceipt, manifest: &RuntimeManifest) -> Option<Self> {
        let api = manifest.api.as_deref()?;
        let actual = SemVersion::try_parse(api)?;
        if receipt.runtime.version != manifest.version || manifest.abi != 1 ||
            actual.release().to_string() != api || actual.major != 0 ||
            actual.compare(&SemVersion::try_parse(LOCAL_API)?).is_lt() { return None; }
        for name in ["kiln/kiln-core.dll", "kiln/host/Kiln.Host.dll", "kiln/host/Kiln.Api.dll", MARKER] {
            let mut files = manifest.files.iter().filter(|f| f.path.eq_ignore_ascii_case(name));
            let file = files.next()?;
            let mut records = receipt.files.iter().filter(|f| f.path.eq_ignore_ascii_case(name));
            let record = records.next()?;
            if files.next().is_some() || records.next().is_some() || file.config || record.config ||
                file.path != name || record.path != name || file.component != "core" || file.size == 0 ||
                record.component.as_deref() != Some("core") || record.sha256 != file.sha256 ||
                record.size != Some(file.size) || (name == MARKER && file.size > 512) { return None; }
            let path = game.join(name);
            crate::engine_mods::refuse_symlink_path(game, &path).ok()?;
            let metadata = std::fs::metadata(&path).ok()?;
            if !metadata.is_file() || metadata.len() != file.size { return None; }
            if name == MARKER {
                #[derive(serde::Deserialize)]
                #[serde(deny_unknown_fields)]
                struct Pin { binding: String }
                let bytes = std::fs::read(&path).ok()?;
                if crate::hash::sha256_hex(&bytes) != file.sha256 ||
                    serde_json::from_slice::<Pin>(&bytes).ok()?.binding != LOCAL_PIN { return None; }
            } else if crate::hash::sha256_file(&path).ok()?.0 != file.sha256 { return None; }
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
            "format":1, "kiln":crate::VERSION, "abi":1, "api":LOCAL_API, "dotnet":"10.0.14",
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
        fs::write(game.join("kiln/kiln.json"), r#"{"mods":{"community_libraries":true}}"#).unwrap();
        assert_eq!(target().unwrap().api, LOCAL_API);
        assert!(Target::installed(&dirs, &game, RunSide::Server).is_none());
        fs::write(game.join("kiln/host/Kiln.Api.dll"), b"older assembly").unwrap();
        assert!(target().is_none());
        fs::write(game.join("kiln/host/Kiln.Api.dll"), b"kiln/host/Kiln.Api.dll").unwrap();
        assert!(target().is_some());
        fs::rename(&selected.file, root.join("retired.zip")).unwrap();
        assert!(target().is_none());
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
        for api in ["0.2.62", "0.2.63-libraries.1", "0.2.64-alpha", "1.0.0"] {
            manifest.api = Some(api.to_owned());
            assert!(Target::matching_files(game, &receipt, &manifest).is_none());
        }
    }
}
