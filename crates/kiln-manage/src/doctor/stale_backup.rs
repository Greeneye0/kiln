//! Repeat-Steam-Verify loop guidance when a stale `.bak` game-data backup coexists with a confirmed
//! separate data-writing loader (standalone ShroudForge or standalone EML).
//!
//! Full Doctor scans only (`hash == true`): the pre-Play quick check stays light.
//! Read-only and non-destructive: Kiln never deletes or modifies `.bak` backups or third-party loaders.

use super::*;
use crate::engines::Engine;
use crate::pe::ProxyKind;
use std::collections::BTreeSet;

/// Maximum standalone mod folders inspected directly under `<game>/mods/`.
const MODS_SCAN_MAX: usize = 64;
/// Maximum raw directory entries read from `<game>/mods/` before sorting.
const MODS_DIR_READ_MAX: usize = 256;
/// Maximum affected mod IDs listed in a Doctor finding.
const MODS_LIST_MAX: usize = 12;
/// Maximum `user.reg` size read when checking Wine/Proton DLL overrides.
const USER_REG_MAX: u64 = 4 << 20;

/// A confirmed separate data-writing loader (`ShroudForge` or `Eml`) that can touch `enshrouded.kfc*`
/// and `.bak` files independently of Kiln's own data management.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct ConfirmedDataLoader {
    /// Game-relative path with '/' separators (`winmm.dll`, `dbghelp.dll`, `kiln/chain/sf.dll`).
    pub file: String,
    pub engine: Engine,
    /// Chain file that loads this DLL (`kiln/chain.ini` or `dinput8-chain.ini`), or `None` for a root proxy DLL.
    pub chain_source: Option<&'static str>,
    /// Modified EML loader's extra feature (e.g. Holster Toggle), when PE inspection identified one.
    pub modified: Option<String>,
}

impl ConfirmedDataLoader {
    fn via_chain(&self) -> bool {
        self.chain_source.is_some()
    }

    fn label(&self) -> String {
        match (self.engine, self.modified.as_deref()) {
            (Engine::Eml, Some(what)) => format!("{} (modified EML: {what})", self.file),
            (Engine::Eml, None) => format!("{} (EML)", self.file),
            (Engine::ShroudForge, _) => format!("{} (ShroudForge)", self.file),
            (other, _) => format!("{} ({})", self.file, other.name()),
        }
    }

    fn key(&self) -> String {
        format!(
            "{}:{}:{}:{}",
            self.file.to_ascii_lowercase(),
            engine_word(self.engine),
            self.chain_source.unwrap_or("root"),
            self.modified.as_deref().unwrap_or("")
        )
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct StaleBackupContext {
    pub loaders: Vec<ConfirmedDataLoader>,
    /// Detailed per-file mismatch strings for the finding text.
    pub backup_details: Vec<String>,
    /// Plain stale backup filenames (`enshrouded.kfc.bak`, `enshrouded.kfc_resources.bak`).
    pub backup_names: Vec<String>,
    /// Combined profile + standalone `<game>/mods/` affected mod IDs.
    pub mods: String,
}

fn inspect_data_loader(game: &Path, rel: &str, chain_source: Option<&'static str>) -> Option<ConfirmedDataLoader> {
    let path = game_file(game, rel).ok()??;
    let bytes = read_bounded(&path, 8 << 20).ok()??;
    let class = crate::pe::inspect_bytes(&bytes);
    let engine = match class.kind {
        ProxyKind::ShroudForge => Engine::ShroudForge,
        ProxyKind::Eml => Engine::Eml,
        _ => return None,
    };
    let file = path
        .strip_prefix(game)
        .ok()
        .map(|p| p.to_string_lossy().replace('\\', "/"))
        .unwrap_or_else(|| rel.to_string());
    Some(ConfirmedDataLoader {
        file,
        engine,
        chain_source,
        modified: (engine == Engine::Eml).then_some(class.modified).flatten(),
    })
}

struct ProtonOverrideCache {
    launch_overrides: Option<String>,
    user_reg: Option<String>,
}

impl ProtonOverrideCache {
    fn load(install: &GameInstall, roots: &[SteamRoot]) -> Self {
        let launch_overrides = crate::game::launch_options_info(install, roots)
            .and_then(|lo| lo.value)
            .and_then(|val| crate::game::overrides_in_launch_options(&val));
        let user_reg = install
            .prefix
            .as_deref()
            .and_then(|prefix| read_bounded(&prefix.join("user.reg"), USER_REG_MAX).ok().flatten())
            .map(|bytes| String::from_utf8_lossy(&bytes).into_owned());
        Self { launch_overrides, user_reg }
    }

    fn loads(&self, file_name: &str) -> bool {
        let base = file_name.rsplit('/').next().unwrap_or(file_name);
        let low = base.to_ascii_lowercase();
        let stem = low.strip_suffix(".dll").unwrap_or(&low);
        if stem.is_empty() {
            return false;
        }
        if let Some(ov) = self.launch_overrides.as_deref()
            && crate::game::overrides_native(ov, stem)
        {
            return true;
        }
        if let Some(reg) = self.user_reg.as_deref()
            && crate::game::user_reg_native(reg, stem)
        {
            return true;
        }
        false
    }
}

fn loader_active_on_platform(
    input: &ScanInput<'_>,
    roots: &[SteamRoot],
    proton_cache: &mut Option<ProtonOverrideCache>,
    loader: &ConfirmedDataLoader,
) -> bool {
    if loader.via_chain() || input.install.platform == Platform::Windows {
        return true;
    }
    if loader.file.eq_ignore_ascii_case("dinput8.dll") {
        return true;
    }
    let kind = match loader.engine {
        Engine::ShroudForge => ModKind::ShroudForge,
        Engine::Eml => ModKind::Eml,
        _ => return false,
    };
    if stood_aside_last_start(&input.install.path, &[kind]) {
        return true;
    }
    let cache = proton_cache.get_or_insert_with(|| ProtonOverrideCache::load(input.install, roots));
    cache.loads(&loader.file)
}

/// Positively PE-verified separate ShroudForge / EML loaders present in the game folder or active chain files
/// that can run on this platform. Never guesses by filename alone and never attributes unrelated loaders
/// (such as `powrprof.dll` SET/Flame/Enshwick) or `[late]`-only entries.
pub(super) fn confirmed_loaders(input: &ScanInput<'_>, roots: &[SteamRoot]) -> Vec<ConfirmedDataLoader> {
    let game = input.install.path.as_path();
    let mut found: Vec<ConfirmedDataLoader> = Vec::new();
    let mut proton_cache: Option<ProtonOverrideCache> = None;
    let mut push = |loader: ConfirmedDataLoader| {
        if !found.iter().any(|x| x.file.eq_ignore_ascii_case(&loader.file))
            && loader_active_on_platform(input, roots, &mut proton_cache, &loader)
        {
            found.push(loader);
        }
    };

    // 1. Root proxy DLL slots (excluding steam_api64.dll).
    for name in crate::engines::PROXY_NAMES {
        if name.eq_ignore_ascii_case("steam_api64.dll") {
            continue;
        }
        if let Some(loader) = inspect_data_loader(game, name, None) {
            push(loader);
        }
    }

    // 2. Active chained entries in kiln/chain.ini ([chain] and [profile]; [late] alone loads nothing).
    if let Ok(Some(bytes)) = chain_bytes(game) {
        let ini = crate::chain::parse(&bytes);
        for entry in ini.chain.iter().chain(&ini.profile) {
            if entry.relative
                && entry.status == crate::chain::EntryStatus::Ok
                && let Some(rel) = mixed::normalize_chain_rel(&entry.path)
                && let Some(loader) = inspect_data_loader(game, &rel, Some(crate::paths::game::CHAIN))
            {
                push(loader);
            }
        }
    }

    // 3. EMF's dinput8-chain.ini ([Chain], [EMF], or before any section; same encoding/comment rules as the proxy).
    if let Ok(Some(path)) = game_file(game, crate::paths::game::EMF_CHAIN)
        && let Ok(Some(bytes)) = read_bounded(&path, crate::chain::MAX_BYTES as u64)
    {
        let text = crate::chain::decode(&bytes);
        for line in crate::chain::lines(&text) {
            let crate::chain::IniLine::Text(section, raw) = line else { continue };
            if section.is_some_and(|s| s != "chain" && s != "emf") {
                continue;
            }
            let value = crate::chain::shared_chain_value(raw);
            if !value.to_ascii_lowercase().ends_with(".dll") {
                continue;
            }
            let (gp, relative) = crate::chain::game_path(value);
            if relative
                && let Some(rel) = normalize_game_rel(&gp)
                && let Some(loader) = inspect_data_loader(game, &rel, Some(crate::paths::game::EMF_CHAIN))
            {
                push(loader);
            }
        }
    }

    found.sort_by(|a, b| {
        let rank = |e: Engine| match e {
            Engine::ShroudForge => 0u8,
            Engine::Eml => 1u8,
            _ => 2u8,
        };
        rank(a.engine)
            .cmp(&rank(b.engine))
            .then_with(|| a.file.to_ascii_lowercase().cmp(&b.file.to_ascii_lowercase()))
    });
    found
}

fn safe_mod_id(raw: &str) -> Option<&str> {
    let id = raw.trim();
    if id.is_empty() || id.chars().count() > 80 || id.chars().any(char::is_control) {
        return None;
    }
    Some(id)
}

fn find_folder_file_ci(game: &Path, folder: &Path, want: &str) -> Option<PathBuf> {
    let direct = folder.join(want);
    if std::fs::symlink_metadata(&direct).is_ok() {
        return crate::engine_mods::refuse_symlink_path(game, &direct).ok().map(|()| direct);
    }
    let rd = std::fs::read_dir(folder).ok()?;
    let mut found = None;
    for entry in rd.take(128).flatten() {
        if entry.file_name().to_string_lossy().eq_ignore_ascii_case(want) {
            if found.is_some() {
                return None;
            }
            found = Some(entry.path());
        }
    }
    let path = found?;
    crate::engine_mods::refuse_symlink_path(game, &path).ok()?;
    Some(path)
}

/// Collects affected EML/ShroudForge mod IDs from the active profile plus enabled standalone folders directly
/// under `<game>/mods/`, refusing symlinks and staying strictly bounded.
fn affected_mods(game: &Path) -> String {
    let mut seen: BTreeSet<String> = BTreeSet::new();
    let mut names: Vec<String> = Vec::new();
    let mut extra = 0usize;
    let mut push = |raw: &str| {
        let Some(id) = safe_mod_id(raw) else { return };
        if seen.insert(id.to_ascii_lowercase()) {
            if names.len() < MODS_LIST_MAX {
                names.push(id.to_string());
            } else {
                extra += 1;
            }
        }
    };

    if let Some(profile) = quick::small_json::<crate::profile::ProfileFile>(game, crate::paths::game::PROFILE)
        .filter(|p| p.format == 1)
    {
        for m in profile.mods.eml.iter().filter(|m| m.enabled) {
            push(&m.id);
        }
        for m in profile.mods.shroudforge.iter().filter(|m| m.enabled) {
            push(&m.id);
        }
        for id in &profile.eml_runtime {
            if !profile.eml_runtime_blocked.contains_key(id) {
                push(id);
            }
        }
    }

    if let Ok(Some(mods_dir)) = game_file(game, "mods")
        && std::fs::symlink_metadata(&mods_dir).is_ok_and(|m| m.is_dir() && !crate::quick::import_is_link(&m))
        && let Ok(rd) = std::fs::read_dir(&mods_dir)
    {
        let mut folders: Vec<(String, PathBuf)> = Vec::new();
        for entry in rd.take(MODS_DIR_READ_MAX).flatten() {
            let p = entry.path();
            if crate::engine_mods::refuse_symlink_path(game, &p).is_err() {
                continue;
            }
            if std::fs::symlink_metadata(&p).is_ok_and(|m| m.is_dir() && !crate::quick::import_is_link(&m)) {
                folders.push((entry.file_name().to_string_lossy().into_owned(), p));
            }
        }
        folders.sort_by(|a, b| a.0.to_ascii_lowercase().cmp(&b.0.to_ascii_lowercase()));
        for (_, folder) in folders.into_iter().take(MODS_SCAN_MAX) {
            // Skip explicitly disabled standalone ShroudForge/EML folders.
            if let Some(ext_path) = find_folder_file_ci(game, &folder, "extended.mod.json")
                && let Ok(Some(ext)) = read_bounded(&ext_path, 64 * 1024)
                && let Ok(v) = serde_json::from_slice::<serde_json::Value>(ext.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&ext))
                && v.get("enabled").and_then(|e| e.as_bool()) == Some(false)
            {
                continue;
            }
            let Some(manifest_path) = find_folder_file_ci(game, &folder, "mod.json") else { continue };
            let Ok(Some(bytes)) = read_bounded(&manifest_path, 64 * 1024) else { continue };
            let Ok(v) = serde_json::from_slice::<serde_json::Value>(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes)) else {
                continue;
            };
            // Skip manifests belonging to EMF or Kiln DLL/C# mods.
            if ["dll", "main", "emf", "emfMin", "emf_api", "entryAssembly"]
                .iter()
                .any(|k| v.get(*k).is_some())
            {
                continue;
            }
            if let Some(id) = v.get("id").and_then(|s| s.as_str()) {
                push(id);
            }
        }
    }

    if extra > 0 {
        format!("{} (+{extra} more)", names.join(", "))
    } else {
        names.join(", ")
    }
}

fn stale_backup_files(
    header_bak: Option<(u64, Option<[u8; 20]>)>,
    resources_bak: Option<(u64, Option<[u8; 20]>)>,
    wanted_header: (u64, Option<[u8; 20]>),
    wanted_resources_size: u64,
) -> (Vec<String>, Vec<String>) {
    let mut names = Vec::new();
    let mut details = Vec::new();
    if let Some((size, sha1)) = header_bak {
        if size != wanted_header.0 {
            names.push(BACKUP_FILES[0].to_string());
            details.push(format!("{} ({size} bytes; Steam's is {})", BACKUP_FILES[0], wanted_header.0));
        } else if sha1.is_some() && wanted_header.1.is_some() && sha1 != wanted_header.1 {
            names.push(BACKUP_FILES[0].to_string());
            details.push(format!("{} (differs from Steam's current build)", BACKUP_FILES[0]));
        }
    }
    if let Some((size, _)) = resources_bak
        && size != wanted_resources_size
    {
        names.push(BACKUP_FILES[1].to_string());
        details.push(format!("{} ({size} bytes; Steam's is {wanted_resources_size})", BACKUP_FILES[1]));
    }
    (names, details)
}

pub(super) fn detect(
    input: &ScanInput<'_>,
    roots: &[SteamRoot],
    header_bak: Option<(u64, Option<[u8; 20]>)>,
    resources_bak: Option<(u64, Option<[u8; 20]>)>,
    wanted_header: (u64, Option<[u8; 20]>),
    wanted_resources_size: u64,
) -> Option<StaleBackupContext> {
    let (backup_names, backup_details) =
        stale_backup_files(header_bak, resources_bak, wanted_header, wanted_resources_size);
    if backup_names.is_empty() {
        return None;
    }
    let loaders = confirmed_loaders(input, roots);
    if loaders.is_empty() {
        return None;
    }
    Some(StaleBackupContext {
        loaders,
        backup_details,
        backup_names,
        mods: affected_mods(&input.install.path),
    })
}

fn format_loaders(loaders: &[ConfirmedDataLoader]) -> String {
    loaders.iter().map(ConfirmedDataLoader::label).collect::<Vec<_>>().join(", ")
}

fn modified_eml_list(loaders: &[ConfirmedDataLoader]) -> Vec<String> {
    loaders
        .iter()
        .filter_map(|l| l.modified.as_deref().map(|m| format!("{} ({m})", l.file)))
        .collect()
}

fn modified_eml_note(loaders: &[ConfirmedDataLoader]) -> String {
    let mods = modified_eml_list(loaders);
    match mods.len() {
        0 => String::new(),
        1 => format!(
            " Note: {} is a modified EML loader with a built-in feature; moving it aside also stops that built-in feature.",
            mods[0]
        ),
        _ => format!(
            " Note: {} are modified EML loaders with built-in features; moving them aside also stops those built-in features.",
            mods.join(", ")
        ),
    }
}

/// Each loader's own action, by where it loads from: a root `dinput8.dll` (Runtime's), other root files (moved out),
/// lines of Kiln's chain file and of EMF's (switched off there).
struct LoaderActions<'a> {
    dinput8: Option<&'a str>,
    root_files: Vec<&'a str>,
    kiln_chain: Vec<&'a str>,
    emf_chain: Vec<&'a str>,
}

fn loader_actions(loaders: &[ConfirmedDataLoader]) -> LoaderActions<'_> {
    let mut a = LoaderActions { dinput8: None, root_files: Vec::new(), kiln_chain: Vec::new(), emf_chain: Vec::new() };
    for l in loaders {
        match l.chain_source {
            None if l.file.eq_ignore_ascii_case("dinput8.dll") => a.dinput8 = Some(l.file.as_str()),
            None => a.root_files.push(l.file.as_str()),
            Some(src) if src == crate::paths::game::CHAIN => a.kiln_chain.push(l.file.as_str()),
            Some(_) => a.emf_chain.push(l.file.as_str()),
        }
    }
    a
}

/// [`loader_action_hint`]'s actions as values for the launcher's own words (33.13: the steps of a repeated Steam check
/// in the player's language): `staleLoadersRuntime` (a root `dinput8.dll`), `staleLoadersMove` (other root files),
/// `staleLoadersChain` (lines of `kiln/chain.ini`) and `staleLoadersEmfChain` (of `dinput8-chain.ini`), each only when
/// it has files.
fn loader_action_args(loaders: &[ConfirmedDataLoader]) -> Vec<(&'static str, String)> {
    let a = loader_actions(loaders);
    let mut out = Vec::new();
    if let Some(file) = a.dinput8 {
        out.push(("staleLoadersRuntime", file.to_owned()));
    }
    for (key, files) in [("staleLoadersMove", &a.root_files), ("staleLoadersChain", &a.kiln_chain), ("staleLoadersEmfChain", &a.emf_chain)] {
        if !files.is_empty() {
            out.push((key, files.join(", ")));
        }
    }
    out
}

fn loader_action_hint(loaders: &[ConfirmedDataLoader]) -> String {
    let LoaderActions { dinput8, root_files, kiln_chain, emf_chain } = loader_actions(loaders);
    let mut actions: Vec<String> = Vec::new();
    if dinput8.is_some() {
        actions.push("use Runtime to install or repair Kiln's dinput8.dll (or Switch from ShroudForge)".into());
    }
    if !root_files.is_empty() {
        actions.push(format!("move {} out of the game folder", root_files.join(", ")));
    }
    if !kiln_chain.is_empty() {
        actions.push(format!("switch off {} in {}", kiln_chain.join(", "), crate::paths::game::CHAIN));
    }
    if !emf_chain.is_empty() {
        actions.push(format!("switch off {} in {}", emf_chain.join(", "), crate::paths::game::EMF_CHAIN));
    }
    if actions.is_empty() {
        "move or switch off the separate loader".into()
    } else {
        actions.join(" and ")
    }
}

/// Returns the player's own step against this loop (the old backups, then each loader's own action and the modified
/// EML note), for a repeated Steam check that offers only steps (`verifyLoop`, 33.13).
fn apply_loop_enrichment(info: &StaleBackupContext, live_summary: &str, f: &mut DoctorFinding) -> String {
    let loaders_text = format_loaders(&info.loaders);
    let backups_joined = info.backup_names.join(", ");
    let backups_detail = info.backup_details.join("; ");
    let modified_list = modified_eml_list(&info.loaders);
    let modified_note = modified_eml_note(&info.loaders);
    let loader_hint = loader_action_hint(&info.loaders);
    let mods_sentence = if info.mods.is_empty() {
        String::new()
    } else {
        format!(" Affected mods: {}.", info.mods)
    };

    f.title = "The game's data files differ from Steam's files, and a stale backup with a separate loader can repeat a Steam Verify loop.".into();
    f.text = format!(
        "{live_summary}. Stale backup on disk: {backups_detail}. Confirmed separate data-writing {}: {loaders_text}. \
         Verifying in Steam replaces {} and {}, but leaves {backups_joined} and {loaders_text} behind; starting the game while both remain can reapply the stale backup pair and repeat the Verify loop. \
         Close the game, move {backups_joined} out of the game folder yourself, and if you want Kiln to manage game data, {loader_hint} (Kiln never deletes backups or third-party loaders automatically).{modified_note} \
         Then verify integrity of game files in Steam once and start through Kiln.{mods_sentence}",
        if info.loaders.len() == 1 { "loader" } else { "loaders" },
        DATA_FILES[0],
        DATA_FILES[1],
    );
    f.args.insert("staleBackupLoaders".into(), loaders_text.clone());
    f.args.insert("staleBackupFiles".into(), backups_joined.clone());
    f.args.insert("staleBackupDetails".into(), backups_detail);
    if !modified_list.is_empty() {
        f.args.insert("modifiedEml".into(), modified_list.join(", "));
    }
    for (key, files) in loader_action_args(&info.loaders) {
        f.args.insert(key.into(), files);
    }
    if !info.mods.is_empty() {
        f.args.insert("mods".into(), info.mods.clone());
    }
    if let Some(fix) = &mut f.fix {
        fix.lines.push(format!(
            "Steam Verify leaves {backups_joined} and {loaders_text} untouched; move {backups_joined} out of the game folder yourself before starting again so the Verify loop does not repeat."
        ));
        let mut parts = vec![fix.token.clone(), info.backup_names.join(","), info.mods.clone()];
        parts.extend(info.loaders.iter().map(ConfirmedDataLoader::key));
        fix.token = token_of(&parts);
    }
    format!(
        "Move {backups_joined} out of the game folder yourself, and if you want Kiln to manage game data, {loader_hint} \
         (Kiln never deletes backups or third-party loaders automatically).{modified_note}"
    )
}

/// Enriches a full-scan `steam-verify` finding when stale `.bak` file(s) and confirmed separate
/// ShroudForge/EML loader(s) can cause repeated Verify loops. Preserves `steam-verify` action and never
/// deletes or modifies any files. Returns the player's step against the loop ([`apply_loop_enrichment`]) when it enriched.
pub(super) fn enrich_steam_verify(
    input: &ScanInput<'_>,
    roots: &[SteamRoot],
    header_bak: Option<(u64, Option<[u8; 20]>)>,
    resources_bak: Option<(u64, Option<[u8; 20]>)>,
    wanted_header: (u64, Option<[u8; 20]>),
    wanted_resources_size: u64,
    live_summary: &str,
    f: &mut DoctorFinding,
) -> Option<String> {
    let info = detect(input, roots, header_bak, resources_bak, wanted_header, wanted_resources_size)?;
    Some(apply_loop_enrichment(&info, live_summary, f))
}

/// Enriches the no-depot-manifest `sfStale` full-scan fallback when confirmed separate ShroudForge/EML
/// loader(s) are present beside both `.bak` files.
pub(super) fn enrich_sf_stale(input: &ScanInput<'_>, roots: &[SteamRoot], f: &mut DoctorFinding) {
    let loaders = confirmed_loaders(input, roots);
    if loaders.is_empty() {
        return;
    }
    let info = StaleBackupContext {
        loaders,
        backup_details: vec![
            format!("{} and {} (from another game build)", BACKUP_FILES[0], BACKUP_FILES[1]),
        ],
        backup_names: vec![BACKUP_FILES[0].into(), BACKUP_FILES[1].into()],
        mods: affected_mods(&input.install.path),
    };
    apply_loop_enrichment(
        &info,
        "ShroudForge reported that the backup pair belongs to another game build",
        f,
    );
}

/// Non-blocking warning after Steam Verify (live `enshrouded.kfc` and `enshrouded.kfc_resources` match Steam,
/// so `steam-verify` history still completes) when stale `.bak` file(s) and confirmed separate
/// ShroudForge/EML loader(s) remain on disk and could reapply the old backup pair on the next start.
pub(super) fn after_verify_finding(
    input: &ScanInput<'_>,
    roots: &[SteamRoot],
    header_bak: Option<(u64, Option<[u8; 20]>)>,
    resources_bak: Option<(u64, Option<[u8; 20]>)>,
    wanted_header: (u64, Option<[u8; 20]>),
    wanted_resources_size: u64,
) -> Option<DoctorFinding> {
    let info = detect(input, roots, header_bak, resources_bak, wanted_header, wanted_resources_size)?;
    let loaders_text = format_loaders(&info.loaders);
    let backups_joined = info.backup_names.join(", ");
    let backups_detail = info.backup_details.join("; ");
    let modified_list = modified_eml_list(&info.loaders);
    let modified_note = modified_eml_note(&info.loaders);
    let loader_hint = loader_action_hint(&info.loaders);
    let mods_sentence = if info.mods.is_empty() {
        String::new()
    } else {
        format!(" Affected mods: {}.", info.mods)
    };
    let backup_phrase = if info.backup_names.len() == 1 {
        "a stale backup file remains"
    } else {
        "stale backup files remain"
    };

    let mut args = BTreeMap::new();
    args.insert("reason".into(), "staleBackupAfterVerify".into());
    args.insert("staleBackupLoaders".into(), loaders_text.clone());
    args.insert("staleBackupFiles".into(), backups_joined.clone());
    args.insert("staleBackupDetails".into(), backups_detail.clone());
    if !modified_list.is_empty() {
        args.insert("modifiedEml".into(), modified_list.join(", "));
    }
    if !info.mods.is_empty() {
        args.insert("mods".into(), info.mods.clone());
    }

    let mut token_parts = vec![
        "stale-backup-after-verify".into(),
        backups_joined.clone(),
        info.mods.clone(),
    ];
    token_parts.extend(info.loaders.iter().map(ConfirmedDataLoader::key));

    let steps = vec![
        format!("Close the game and move the stale backup {} out of the game folder to a safe location (Kiln never deletes backups automatically).", backups_joined),
        format!("If you want Kiln to manage game data instead of a separate loader, {loader_hint} (keep a copy so you can put it back).{modified_note}"),
        "Start the game through Kiln so a fresh backup is created from Steam's current game files.".into(),
    ];

    Some(DoctorFinding {
        id: "game-data-not-steam".into(),
        check: Check::GameData,
        level: Level::Warning,
        title: "Steam's game data is clean now, but a stale backup and separate loader can re-break it on the next start.".into(),
        text: format!(
            "{} and {} currently match Steam's files, but {backup_phrase} ({backups_detail}) alongside confirmed separate data-writing {}: {loaders_text}. \
             Starting the game while both remain can reapply the old backup pair over Steam's verified files and restart the Steam Verify loop. \
             Move {backups_joined} out of the game folder yourself before starting again (and {loader_hint} if letting Kiln manage game data).{modified_note}{mods_sentence}",
            DATA_FILES[0],
            DATA_FILES[1],
            if info.loaders.len() == 1 { "loader" } else { "loaders" },
        ),
        args,
        fix: Some(Fix {
            kind: FixKind::Advice,
            action: None,
            changes: Vec::new(),
            lines: Vec::new(),
            undo: false,
            game_closed: false,
            version: None,
            page: None,
            steps,
            token: token_of(&token_parts),
            blocked: None,
        }),
        fingerprint: None,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn loader(file: &str, engine: Engine, chain_source: Option<&'static str>, modified: Option<&str>) -> ConfirmedDataLoader {
        ConfirmedDataLoader { file: file.into(), engine, chain_source, modified: modified.map(Into::into) }
    }

    /// The launcher words each loader's own action from these values (33.13): the same groups as the English hint.
    #[test]
    fn loader_action_args_group_each_loader_as_the_english_hint_does() {
        let loaders = [
            loader("DINPUT8.dll", Engine::ShroudForge, None, None),
            loader("winmm.dll", Engine::ShroudForge, None, None),
            loader("dbghelp.dll", Engine::Eml, None, Some("Holster Toggle")),
            loader("kiln/chain/sf.dll", Engine::ShroudForge, Some(crate::paths::game::CHAIN), None),
            loader("eml/loader.dll", Engine::Eml, Some(crate::paths::game::EMF_CHAIN), None),
        ];
        assert_eq!(loader_action_args(&loaders), [
            ("staleLoadersRuntime", "DINPUT8.dll".to_owned()),
            ("staleLoadersMove", "winmm.dll, dbghelp.dll".to_owned()),
            ("staleLoadersChain", "kiln/chain/sf.dll".to_owned()),
            ("staleLoadersEmfChain", "eml/loader.dll".to_owned()),
        ]);
        let hint = loader_action_hint(&loaders);
        assert!(hint.starts_with("use Runtime to install or repair Kiln's dinput8.dll"), "{hint}");
        assert!(hint.contains("move winmm.dll, dbghelp.dll out of the game folder"), "{hint}");
        assert!(hint.contains("switch off kiln/chain/sf.dll in kiln/chain.ini") && hint.contains("switch off eml/loader.dll in dinput8-chain.ini"), "{hint}");
        // only the groups that have files
        assert_eq!(loader_action_args(&loaders[1..2]), [("staleLoadersMove", "winmm.dll".to_owned())]);
        assert!(loader_action_args(&[]).is_empty());
    }
}
