//! The Kiln mods that runtime parts install, and the parts a game lacks that a switched-on mod needs
//! (docs/kiln/launcher/bundle.md, "Kiln mods in runtime parts"). A part installs a Kiln mod when its files hold
//! `kiln/mods/<folder>/kiln.mod.json` (the `admin` part: `kiln/mods/kiln-admin`, Kiln.Admin). On a game client the
//! admin part is optional (`sides: ["server"]`, `optionalSides: ["client"]`), so a client host that runs Kilnwarden,
//! which depends on `kiln-admin`, has none until the launcher adds the part: [`needed`] names it, the preview counts its
//! mod as there, and Play installs it (`InstallOptions::add`) before the game starts. Kiln.Host loads the mod folders
//! the install receipt lists whatever the profile's Kiln drop-ins switch says (Mods.DropinFolders), as [`owned`] does.

use crate::bundle::RuntimeManifest;
use crate::{Error, ErrorCode, Result};
use crate::manifest::{KILN_MANIFEST, KilnManifest, RunSide};
use crate::paths::DataDirs;
use std::collections::BTreeSet;
use std::path::Path;

/// The largest kiln.mod.json read from a bundle or a game folder.
const MAX_MANIFEST: u64 = 256 * 1024;

/// One Kiln mod folder of a runtime part.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PartFolder {
    /// The component (`admin`).
    pub part: String,
    /// Game-relative, `/` separated: `kiln/mods/kiln-admin`.
    pub folder: String,
}

/// A Kiln mod a runtime part installs, with its manifest as the bundle holds it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PartMod {
    pub part: String,
    pub folder: String,
    pub manifest: KilnManifest,
}

/// A Kiln mod folder of the game's installed bundle, as the found scan needs it ([`of_game`]).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct GamePart {
    pub folder: PartFolder,
    /// The game's receipt has the part: the folder is the runtime's own.
    pub installed: bool,
    /// The id of the mod the part installs there (the bundle's kiln.mod.json); None when it cannot be read.
    pub id: Option<String>,
}

/// The Kiln mod folders of every part of `m`: each `kiln/mods/<folder>/kiln.mod.json` in its files.
pub fn folders(m: &RuntimeManifest) -> Vec<PartFolder> {
    m.files
        .iter()
        .filter_map(|f| {
            let rest = f.path.strip_prefix("kiln/mods/")?;
            let (folder, file) = rest.split_once('/')?;
            (file == KILN_MANIFEST && !folder.is_empty()).then(|| PartFolder { part: f.component.clone(), folder: format!("kiln/mods/{folder}") })
        })
        .collect()
}

/// The game's install receipt and the manifest and file of the bundle it names, when that bundle is in `<data>/runtime/`.
fn installed(dirs: &DataDirs, game: &Path) -> Option<(crate::install::InstallReceipt, RuntimeManifest, std::path::PathBuf)> {
    let receipt = crate::install::read_receipt(game).ok().flatten()?;
    let b = crate::bundle::find(dirs, &receipt.runtime.version).ok()?;
    let m = crate::bundle::read(&b.file).ok()?;
    Some((receipt, m, b.file))
}

/// The manifest a part installs at `folder`, read from the bundle file (size and sha256 checked). Each bundle's are read
/// once while the file is unchanged: the preview asks on every profile_resolve with a game.
fn bundled_manifest(bundle: &Path, folder: &str) -> Result<KilnManifest> {
    type Read = std::sync::Arc<Vec<(String, std::result::Result<KilnManifest, Error>)>>;
    static MANIFESTS: std::sync::LazyLock<crate::filecache::Memo<Read>> = std::sync::LazyLock::new(|| crate::filecache::Memo::new(16));
    let all = MANIFESTS.get(bundle, |b| -> Result<Read> {
        let m = crate::bundle::read(b)?;
        Ok(std::sync::Arc::new(folders(&m).into_iter().map(|f| {
            let parsed = crate::bundle::read_file(b, &format!("{}/{KILN_MANIFEST}", f.folder), MAX_MANIFEST)
                .and_then(|bytes| crate::manifest::parse_kiln(&crate::manifest::decode_text(&bytes)));
            (f.folder, parsed)
        }).collect()))
    })?;
    all.iter().find(|(f, _)| f == folder).map(|(_, m)| m.clone())
        .unwrap_or_else(|| Err(Error::not_found(format!("{folder}/{KILN_MANIFEST} is not in the bundle"))))
}

/// The id a game folder's kiln.mod.json says, read loosely (a manifest an older or newer Kiln wrote may not pass
/// today's checks, but its id is still its id). None: no manifest, or no id in it.
fn folder_id(dir: &Path) -> Option<String> {
    let path = dir.join(KILN_MANIFEST);
    if std::fs::metadata(&path).ok()?.len() > MAX_MANIFEST {
        return None;
    }
    let text = crate::manifest::decode_text(&std::fs::read(&path).ok()?);
    if let Ok(m) = crate::manifest::parse_kiln(&text) {
        return Some(m.id);
    }
    serde_json::from_str::<serde_json::Value>(&text).ok()?.get("id")?.as_str().map(str::to_owned)
}

/// The Kiln mod folders of the game's installed bundle (its receipt's version, from `<data>/runtime/`), each with
/// whether the receipt has its part and the id of its mod. Empty without a receipt or that bundle.
pub fn of_game(dirs: &DataDirs, game: &Path) -> Vec<GamePart> {
    let Some((receipt, m, file)) = installed(dirs, game) else { return Vec::new() };
    folders(&m)
        .into_iter()
        .map(|f| {
            let installed = receipt.runtime.components.contains(&f.part);
            let id = bundled_manifest(&file, &f.folder).ok().map(|m| m.id);
            GamePart { folder: f, installed, id }
        })
        .collect()
}

/// The `kiln/mods/<folder>` mod folders the game's receipt lists (their kiln.mod.json is a receipt file): the runtime's
/// own Kiln mods. Kiln.Host loads them even with the profile's Kiln drop-ins off (Mods.DropinFolders reads the same
/// receipt), so the preview counts them as there too. Folder names, lower case.
pub fn owned(game: &Path) -> BTreeSet<String> {
    crate::install::read_receipt(game).ok().flatten().map(|r| owned_in(&r)).unwrap_or_default()
}

/// [`owned`] of a receipt already read.
pub fn owned_in(r: &crate::install::InstallReceipt) -> BTreeSet<String> {
    r.files
        .iter()
        .filter_map(|f| {
            let p = f.path.replace('\\', "/").to_ascii_lowercase();
            let (folder, file) = p.strip_prefix("kiln/mods/")?.split_once('/')?;
            (file == KILN_MANIFEST && !folder.is_empty()).then(|| folder.to_owned())
        })
        .collect()
}

/// The Kiln mods of the parts the game's installed bundle offers on `side` that the game does not have (its receipt
/// lacks the part). Empty without a receipt, without that bundle in `<data>/runtime/`, or when a manifest cannot be read.
pub fn absent(dirs: &DataDirs, game: &Path, side: RunSide) -> Vec<PartMod> {
    let Some((receipt, m, file)) = installed(dirs, game) else { return Vec::new() };
    folders(&m)
        .into_iter()
        .filter(|f| !receipt.runtime.components.contains(&f.part) && m.components.get(&f.part).is_some_and(|c| c.is_for(side)))
        .filter_map(|f| {
            let manifest = bundled_manifest(&file, &f.folder).ok()?;
            Some(PartMod { part: f.part, folder: f.folder, manifest })
        })
        .collect()
}

/// Of `absent`, the mods some switched-on mod needs: a dependency that is not optional of a mod in `mods` (the
/// profile's switched-on Kiln mods that load on this side), or of a part's mod needed that way, that none of `mods`
/// provides. A copy of the same id put into the game folder by hand does not count: the part replaces it with this Kiln's.
pub fn needed<'a>(mods: &[&KilnManifest], absent: &'a [PartMod]) -> Vec<&'a PartMod> {
    let provided: BTreeSet<&str> = mods.iter().map(|m| m.id.as_str()).collect();
    let mut out: Vec<&PartMod> = Vec::new();
    let mut queue: Vec<&KilnManifest> = mods.to_vec();
    while let Some(m) = queue.pop() {
        for d in m.dependencies.iter().filter(|d| !d.optional && !provided.contains(d.id.as_str())) {
            if let Some(p) = absent.iter().find(|p| p.manifest.id == d.id)
                && !out.iter().any(|o| o.folder == p.folder)
            {
                out.push(p);
                queue.push(&p.manifest);
            }
        }
    }
    out.sort_by(|a, b| a.folder.cmp(&b.folder));
    out
}

/// Kiln.Admin's kiln.mod.json in this source tree: tools/package/stage.sh builds mods/Kiln.Admin and stages that file
/// unchanged into the `admin` part's `kiln/mods/kiln-admin`.
const ADMIN_MANIFEST: &str = include_str!("../../../mods/Kiln.Admin/kiln.mod.json");

/// A Kiln mod of this Kiln's own runtime parts, with its part's component as tools/package/stage.sh declares it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct OwnPart {
    pub part: PartMod,
    pub component: crate::bundle::RuntimeComponent,
}

/// The Kiln mods this Kiln's runtime parts install, for a check with no game and no bundle at hand (the pack check): the
/// `admin` part's Kiln.Admin, installed on a server by default and offered on a game client, where Play adds it when a
/// switched-on mod needs it ([`needed`]). The other parts install plugins and tools, no Kiln mod. Empty if Kiln.Admin's
/// manifest cannot be read (a test guards it).
pub fn this_kiln() -> Vec<OwnPart> {
    let Ok(manifest) = crate::manifest::parse_kiln(ADMIN_MANIFEST) else { return Vec::new() };
    let component = crate::bundle::RuntimeComponent { sides: vec![RunSide::Server], default: true, optional_sides: vec![RunSide::Client],
        requires: vec!["core".into()], description: None };
    vec![OwnPart { part: PartMod { part: "admin".into(), folder: "kiln/mods/kiln-admin".into(), manifest }, component }]
}

/// The parts of `needed`, each once, sorted.
pub fn parts_of(needed: &[&PartMod]) -> Vec<String> {
    let mut parts: Vec<String> = needed.iter().map(|p| p.part.clone()).collect();
    parts.sort();
    parts.dedup();
    parts
}

/// Before an install that brings a part's Kiln mod folder the game's receipt does not list yet: the folder already in
/// the game must be a copy of that same mod (its kiln.mod.json says the bundle's id), which the install then takes over
/// (backed up and replaced, step 7). A folder that holds another mod (another id, or no readable id) is the player's
/// own: the install is refused, naming it, and nothing is touched. `files`: what the install writes.
pub fn refuse_foreign_folders(game: &Path, bundle: &Path, manifest: &RuntimeManifest, files: &[crate::bundle::RuntimeFile],
                              old: Option<&crate::install::InstallReceipt>) -> Result<()> {
    for f in folders(manifest) {
        let marker = format!("{}/{KILN_MANIFEST}", f.folder);
        if !files.iter().any(|x| x.path == marker) {
            continue;
        }
        let owned = old.is_some_and(|r| r.files.iter().any(|x| x.path.replace('\\', "/").eq_ignore_ascii_case(&marker)));
        let dir = game.join(&f.folder);
        if owned || !dir.is_dir() {
            continue;
        }
        let want = bundled_manifest(bundle, &f.folder)?.id;
        let has_files = std::fs::read_dir(&dir).map(|mut d| d.next().is_some()).unwrap_or(true);
        let found = folder_id(&dir);
        let same = match &found {
            Some(id) => *id == want,
            None => !has_files,
        };
        if !same {
            let what = match &found {
                Some(id) => format!("another mod ({id})"),
                None => "files that are not Kiln's".to_owned(),
            };
            return Err(Error::new(ErrorCode::Conflict, format!(
                "{} holds {what}, and Kiln's {} part installs {want} there; move that folder out of kiln/mods (or rename it) and try again",
                f.folder, f.part)).with_detail(serde_json::json!({ "folder": f.folder, "part": f.part, "found": found, "expected": want })));
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    /// [`this_kiln`] says what tools/package/stage.sh makes: Kiln.Admin's manifest staged at kiln/mods/kiln-admin by the
    /// `admin` part, a default on a server and optional on a game client, and no other part staging a Kiln mod (the
    /// samples' hello is the non-default `samples` part's). A change there has to change [`this_kiln`] too.
    #[test]
    fn this_kilns_parts_are_what_the_stage_makes() {
        let stage = include_str!("../../../tools/package/stage.sh");
        let parts = this_kiln();
        assert_eq!(parts.len(), 1, "{parts:?}");
        let p = &parts[0];
        assert_eq!((p.part.part.as_str(), p.part.folder.as_str()), ("admin", "kiln/mods/kiln-admin"));
        assert_eq!(p.part.manifest.id, "kiln-admin");
        assert_eq!(p.part.manifest.side, crate::manifest::Side::Server);
        assert_eq!(stage.matches("stage_mod \"").count(), 1, "another part stages a Kiln mod");
        assert!(stage.contains(r#"stage_mod "$out/mods/kiln-admin" admin kiln-admin"#));
        let line = stage.lines().map(str::trim).find(|l| l.starts_with(r#""admin": {"#)).expect("the stage declares the admin part");
        let sides = |v: &[RunSide]| v.iter().map(|s| serde_json::to_string(s).unwrap()).collect::<Vec<_>>().join(", ");
        assert!(line.contains(&format!(r#""sides": [{}]"#, sides(&p.component.sides))), "{line}");
        assert!(line.contains(&format!(r#""optionalSides": [{}]"#, sides(&p.component.optional_sides))), "{line}");
        assert!(line.contains(r#""default": True"#) && p.component.default, "{line}");
        assert!(line.contains(r#""requires": ["core"]"#) && p.component.requires == ["core"], "{line}");
        assert!(p.component.is_default_for(RunSide::Server) && !p.component.is_default_for(RunSide::Client) && p.component.is_for(RunSide::Client));
    }
}
