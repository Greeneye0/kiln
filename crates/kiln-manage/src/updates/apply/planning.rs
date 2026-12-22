//! What an update would do: each new version found at its source and judged against the games of the profile, and
//! the mods that need each other put together. Nothing is written.

use super::env::{self, Runtime};
use super::{Blocked, Ctx, Group, Plan, PlanMod, Source, Wanted, Why};
use crate::library::LibraryRef;
use crate::manifest::{Clients, KilnManifest, ModKind, Side, UpdatesSpec};
use crate::net::{Client, Request};
use crate::profile::{DataDirMode, Profile, ProfileMod};
use crate::semver::SemVersion;
use crate::task::Progress;
use crate::updates::github_select::{self, Declared, Release};
use crate::updates::status::{Compatibility, ModUpdateStatus, UpdateState};
use crate::updates::{cache, github, history, receipt, Provider, STALE_AFTER_SECS};
use crate::{Error, ErrorCode, Result};
use std::path::{Path, PathBuf};

const GITHUB_API_VERSION: &str = "2022-11-28";
const MAX_RELEASE_BYTES: u64 = 2 * 1024 * 1024;

/// What is read once for the whole plan.
struct Read {
    history: Vec<history::Entry>,
    receipts: receipt::ReceiptFile,
    cache: cache::CacheFile,
    now: i64,
    /// Whether the Nexus Mods account may download (asked once).
    premium: Option<std::result::Result<bool, String>>,
}

pub(super) fn canceled(progress: &mut dyn Progress) -> Result<()> {
    if progress.canceled() {
        return Err(Error::new(ErrorCode::Canceled, "The update was canceled."));
    }
    Ok(())
}

/// A version as this module compares it: a tag's leading `v` does not count.
pub(super) fn version_of(v: &str) -> Option<SemVersion> {
    SemVersion::try_parse(v.strip_prefix('v').unwrap_or(v))
}

/// Whether two spellings name the same version.
fn same_version(a: &str, b: &str) -> bool {
    match (version_of(a), version_of(b)) {
        (Some(x), Some(y)) => x.compare(&y) == std::cmp::Ordering::Equal,
        _ => a == b,
    }
}

pub(super) fn plan(ctx: &Ctx, profile: &str, wanted: &[Wanted], progress: &mut dyn Progress) -> Result<Plan> {
    let profile = crate::profile::get(ctx.dirs, profile)?;
    let games = env::games(ctx, &profile.id)?;
    let mut read = Read {
        history: history::list(ctx.dirs)?,
        receipts: receipt::load(ctx.dirs)?,
        cache: cache::load(ctx.dirs),
        now: crate::util::now_unix(),
        premium: None,
    };
    let mut found: Vec<(PlanMod, Vec<String>)> = Vec::new();
    let mut blocked: Vec<Blocked> = Vec::new();
    for (i, w) in wanted.iter().enumerate() {
        canceled(progress)?;
        progress.report(Some(i as f32 / wanted.len() as f32), &format!("looking up {}", w.status.name));
        let r = &w.status.library_ref;
        if found.iter().any(|(m, _)| m.kind == r.kind && m.id == r.id) || blocked.iter().any(|b| b.kind == r.kind && b.id == r.id) {
            continue;
        }
        match one(ctx, &profile, &games, &mut read, &w.status)? {
            Ok((mut m, needs)) => {
                m.confirmed = w.confirmed;
                found.push((m, needs));
            }
            Err(b) => blocked.push(b),
        }
    }
    let groups = grouped(found);
    let download_bytes = groups.iter().flat_map(|g| &g.mods)
        .filter(|m| !in_library(&read.receipts, m.kind, &m.id, &m.source))
        .filter_map(|m| m.size).sum();
    Ok(Plan {
        running: env::running(ctx, &profile.id)?.map(|g| g.id),
        server_bound: profile.server.is_some(),
        keeps_none: crate::kept::keep_count(ctx.dirs) == 0,
        profile: profile.id,
        groups,
        blocked,
        download_bytes,
    })
}

/// Mods whose installed versions depend on each other make one group, so a mod and the libraries it needs go together.
fn grouped(found: Vec<(PlanMod, Vec<String>)>) -> Vec<Group> {
    let mut of: Vec<usize> = (0..found.len()).collect();
    for i in 0..found.len() {
        for j in 0..found.len() {
            if i != j && found[i].0.kind == found[j].0.kind && found[i].1.contains(&found[j].0.id) {
                let (from, to) = (of[i].max(of[j]), of[i].min(of[j]));
                of.iter_mut().filter(|g| **g == from).for_each(|g| *g = to);
            }
        }
    }
    let mut groups: Vec<(usize, Group)> = Vec::new();
    for (i, (m, _)) in found.into_iter().enumerate() {
        match groups.iter_mut().find(|(g, _)| *g == of[i]) {
            Some((_, group)) => group.mods.push(m),
            None => groups.push((of[i], Group { id: format!("{}/{}", m.kind.as_str(), m.id), mods: vec![m] })),
        }
    }
    groups.into_iter().map(|(_, g)| g).collect()
}

/// The Library already holds exactly what the source would send.
fn in_library(receipts: &receipt::ReceiptFile, kind: ModKind, id: &str, source: &Source) -> bool {
    super::download::held(receipts, kind, id, source).is_some()
}

struct Refusal {
    why: Why,
    message: String,
}

fn refusal(why: Why, message: impl Into<String>) -> Refusal {
    Refusal { why, message: message.into() }
}

/// What the source says about the new version.
struct FromSource {
    source: Source,
    published: Option<String>,
    size: Option<u64>,
    declared: Option<Declared>,
}

fn one(ctx: &Ctx, profile: &Profile, games: &[Runtime], read: &mut Read, s: &ModUpdateStatus)
       -> Result<std::result::Result<(PlanMod, Vec<String>), Blocked>> {
    let r = &s.library_ref;
    let name = &s.name;
    let blocked = |why: Why, message: String, api: Option<String>| Blocked {
        kind: r.kind,
        id: r.id.clone(),
        name: name.clone(),
        version: s.candidate_version.clone(),
        why,
        message,
        api,
        page_url: s.page_url.clone(),
    };
    let no = |why: Why, message: String| Ok(Err(blocked(why, message, None)));
    let again = format!("Couldn't check {name}. Check for updates again.");

    let Some(have) = profile.mods.list(r.kind).iter().find(|m| m.id == r.id) else {
        return no(Why::Unavailable, format!("{name} is not in this profile."));
    };
    // the check speaks of the Library's newest version: this profile may still have an older one
    let in_library = s.state == UpdateState::Current
        && version_of(&r.version).zip(version_of(&have.version)).is_some_and(|(n, o)| n.compare(&o) == std::cmp::Ordering::Greater)
        && s.candidate_version.as_deref().is_none_or(|c| same_version(c, &r.version) || same_version(c, &s.installed_version));
    match s.state {
        UpdateState::Available | UpdateState::NewUpload => {}
        UpdateState::Current if in_library => {}
        UpdateState::Current => return no(Why::NotNewer, format!("{name} has no newer version.")),
        _ => return no(Why::NotChecked, again),
    }
    let fresh = s.checked_at.as_deref().and_then(crate::util::parse_rfc3339)
        .is_some_and(|t| read.now - t <= STALE_AFTER_SECS && t - read.now <= 300);
    if s.stale || !fresh {
        return no(Why::NotChecked, again);
    }
    let version = if in_library { Some(r.version.clone()) } else { s.candidate_version.clone() };
    let Some(version) = version else { return no(Why::NotChecked, again) };
    if let (Some(new), Some(old)) = (version_of(&version), version_of(&have.version)) {
        let order = new.compare(&old);
        // a new upload of a file may keep its version number; nothing is ever downgraded
        if order == std::cmp::Ordering::Less || (order == std::cmp::Ordering::Equal && s.state == UpdateState::Available) {
            return no(Why::NotNewer, format!("{name} {version} is not newer than the {} you have.", have.version));
        }
    }
    if undone(read, &profile.id, s, &version) {
        return no(Why::Undone, format!("You went back from {name} {version}, so it isn't offered again."));
    }
    if let Some(pack) = crate::modpack::pack::pinned_by(ctx.dirs, &profile.id, r.kind, &r.id)? {
        return no(Why::Pinned, format!("{name} comes from {pack} and updates with it. Choose \"Manage it myself\" to update it on its own."));
    }
    let Some(source) = &s.source else { return no(Why::Unavailable, format!("{name} has no place to update from.")) };
    let got = match source.provider {
        _ if in_library => from_library(ctx, r),
        Provider::Github => from_github(ctx, read, s, &version),
        Provider::Nexus => from_nexus(ctx, read, s),
        Provider::Crucible => from_crucible(ctx, s),
    };
    let got = match got {
        Ok(x) => x,
        Err(e) => return no(e.why, e.message),
    };

    let installed = env::manifest_in(&crate::library::path_of(ctx.dirs, r)?);
    let side = installed.as_ref().map(|m| m.side);
    let judge = |installed_side: Option<Side>| env::fit(games, |_, api| match &got.declared {
        Some(d) => github_select::compatibility_for_kind(Some(d), api, installed_side, r.kind),
        None => Compatibility::Unknown,
    });
    let fit = judge(side);
    if fit == Compatibility::Incompatible {
        if judge(None) == Compatibility::Incompatible {
            let api = got.declared.as_ref().map(|d| d.api_version.clone());
            let needs = api.as_deref().map(|a| format!(" (mod API {a})")).unwrap_or_default();
            return Ok(Err(blocked(Why::NeedsNewerKiln, format!("{name} {version} needs a newer Kiln{needs}. Update Kiln first."), api)));
        }
        return no(Why::Unavailable, format!("{name} {version} no longer loads where the one you have does."));
    }
    let needs = installed.as_ref()
        .map(|m| m.dependencies.iter().filter(|d| !d.optional).map(|d| d.id.clone()).collect())
        .unwrap_or_default();
    Ok(Ok((
        PlanMod {
            kind: r.kind,
            id: r.id.clone(),
            name: name.clone(),
            from: LibraryRef { kind: r.kind, id: have.id.clone(), version: have.version.clone(), hash: have.hash.clone() },
            version,
            source: got.source,
            fit,
            side,
            shared_with_server: installed.as_ref().is_some_and(shared),
            published: got.published,
            size: got.size,
            data_too_big: data_too_big(ctx, profile, games, have),
            confirmed: false,
            page_url: s.page_url.clone(),
        },
        needs,
    )))
}

/// A server and its players need the same version of this mod.
fn shared(m: &KilnManifest) -> bool {
    m.side != Side::Client && m.players_clients() != Clients::None
}

/// The player went back from this version in this profile.
fn undone(read: &Read, profile: &str, s: &ModUpdateStatus, version: &str) -> bool {
    let r = &s.library_ref;
    let identity = s.candidate_identity.as_ref();
    let sha = identity.and_then(|c| c.artifact_sha256.as_deref());
    read.history.iter().filter(|e| e.undone && e.profile == profile).flat_map(|e| &e.changes)
        .filter(|c| c.kind == r.kind && c.id == r.id)
        .any(|c| {
            same_version(&c.to.version, version)
                || sha.is_some_and(|sha| read.receipts.receipt(&c.to).and_then(|x| x.artifact_sha256.as_deref()) == Some(sha))
        })
}

// ------------------------------------------------------------------------------------------------ sources

/// The Library's entry: what it declares is read from its own manifest.
fn from_library(ctx: &Ctx, r: &LibraryRef) -> std::result::Result<FromSource, Refusal> {
    let folder = crate::library::path_of(ctx.dirs, r)
        .map_err(|_| refusal(Why::Unavailable, "The newer version is no longer in the Library. Check for updates again."))?;
    let declared = (r.kind == ModKind::Kiln).then(|| env::manifest_in(&folder)).flatten()
        .map(|m| Declared { side: m.side, api_version: m.api_version });
    Ok(FromSource { source: Source::Library { hash: r.hash.clone() }, published: None, size: None, declared })
}

/// One release by its id, with the date it was published.
fn release(ctx: &Ctx, repository: &str, id: &str) -> std::result::Result<(Release, Option<String>), Refusal> {
    let gone = || refusal(Why::Unavailable, "The release is not on GitHub as the check saw it. Check for updates again.");
    let client = Client::new(github::policy(), ctx.github, &github::user_agent());
    let request = Request::get(format!("https://{}/repos/{repository}/releases/{id}", github::API_HOST))
        .header("Accept", "application/vnd.github+json")
        .header("X-GitHub-Api-Version", GITHUB_API_VERSION)
        .max_response(MAX_RELEASE_BYTES);
    let answer = client.send(request)
        .map_err(|_| refusal(Why::NotChecked, "Couldn't reach GitHub. Check your connection and try again."))?;
    match answer.status {
        200 => {}
        403 | 429 => return Err(refusal(Why::NotChecked, "GitHub limits how often it can be asked. Try again in a while.")),
        404 => return Err(gone()),
        n => return Err(refusal(Why::NotChecked, format!("GitHub answered with an error ({n}). Try again later."))),
    }
    let value: serde_json::Value = serde_json::from_slice(&answer.body).map_err(|_| gone())?;
    let published = value.get("published_at").and_then(|p| p.as_str()).map(str::to_string);
    let mut list = b"[".to_vec();
    list.extend_from_slice(&answer.body);
    list.push(b']');
    let release = github_select::parse_page(&list).and_then(|mut l| l.pop()).ok_or_else(gone)?;
    Ok((release, published))
}

fn from_github(ctx: &Ctx, read: &Read, s: &ModUpdateStatus, version: &str) -> std::result::Result<FromSource, Refusal> {
    let changed = || refusal(Why::Unavailable, "The release changed since the check. Check for updates again.");
    let source = s.source.as_ref().ok_or_else(changed)?;
    let repository = match &source.spec {
        Some(UpdatesSpec::Github { repository, .. }) => repository.clone(),
        _ => source.destination.clone(),
    };
    let identity = s.candidate_identity.as_ref().ok_or_else(changed)?;
    let (Some(release_id), Some(tag), Some(asset_id), Some(asset_name)) =
        (&identity.release_id, &identity.tag, &identity.asset_id, &identity.asset_name)
    else {
        return Err(refusal(Why::NoChecksum, format!("{} {version} has no download Kiln can check. Get it on its page.", s.name)));
    };
    if !crate::publish::config::is_repository(&repository) || !release_id.bytes().all(|b| b.is_ascii_digit())
        || !crate::release_binding::is_asset_name(asset_name)
    {
        return Err(changed());
    }
    let (release, published) = release(ctx, &repository, release_id)?;
    let asset = release.assets.iter().find(|a| &a.id == asset_id && &a.name == asset_name).ok_or_else(changed)?;
    if release.draft || &release.tag != tag {
        return Err(changed());
    }
    let sha256 = match (&identity.artifact_sha256, &asset.sha256) {
        (Some(a), Some(b)) if !a.eq_ignore_ascii_case(b) => return Err(changed()),
        (Some(a), _) => a.to_ascii_lowercase(),
        (None, Some(b)) => b.clone(),
        (None, None) => {
            return Err(refusal(Why::NoChecksum, format!("{} {version} comes without a checksum, so Kiln won't install it. Get it on its page.", s.name)));
        }
    };
    if !crate::release_binding::is_sha256_hex(&sha256) {
        return Err(changed());
    }
    // what the release's kiln-release.json declared, as the check remembered it
    let declared = read.cache.entries.values()
        .filter(|e| e.destination == repository.to_ascii_lowercase() && e.mod_id == s.library_ref.id)
        .find_map(|e| match &e.selection.as_ref()?.outcome {
            github_select::Outcome::Candidate(c) if &c.release_id == release_id => c.declared.clone(),
            _ => None,
        });
    Ok(FromSource {
        size: Some(asset.size),
        published,
        declared,
        source: Source::Github {
            repository,
            release_id: release_id.clone(),
            tag: tag.clone(),
            asset_id: asset_id.clone(),
            asset: asset_name.clone(),
            size: asset.size,
            sha256,
        },
    })
}

fn from_nexus(ctx: &Ctx, read: &mut Read, s: &ModUpdateStatus) -> std::result::Result<FromSource, Refusal> {
    let name = &s.name;
    let Some(catalog) = ctx.nexus.filter(|_| crate::nexus::enabled()) else {
        return Err(refusal(Why::Unavailable, format!("This build of Kiln doesn't download from Nexus Mods. Get {name} on its page.")));
    };
    let premium_only = || refusal(Why::NotPremium, format!("Nexus Mods lets only Premium members download from Kiln. Get {name} on its page."));
    if !catalog.client().has_credentials() {
        return Err(premium_only());
    }
    let premium = read.premium.get_or_insert_with(|| catalog.client().validate().map(|a| a.premium).map_err(|e| e.message));
    match premium {
        Ok(true) => {}
        Ok(false) => return Err(premium_only()),
        Err(e) => return Err(refusal(Why::NotChecked, format!("Couldn't reach Nexus Mods: {e}"))),
    }
    let changed = || refusal(Why::NotChecked, format!("Couldn't check {name}. Check for updates again."));
    let Some(UpdatesSpec::Nexus { mod_id, file_chain_id, .. }) = s.source.as_ref().and_then(|x| x.spec.as_ref()) else {
        return Err(changed());
    };
    let file_id = s.candidate_identity.as_ref().and_then(|c| c.file_version_id.clone()).ok_or_else(changed)?;
    let version = catalog.client().file_version_by_gsid(crate::nexus::catalog::GAME, &file_id)
        .map_err(|e| refusal(Why::NotChecked, format!("Couldn't reach Nexus Mods: {}", e.message)))?;
    Ok(FromSource {
        published: Some(version.uploaded_at).filter(|d| !d.is_empty()),
        size: None,
        declared: None,
        source: Source::Nexus { mod_id: mod_id.to_string(), file_id, chain_id: file_chain_id.clone() },
    })
}

fn from_crucible(ctx: &Ctx, s: &ModUpdateStatus) -> std::result::Result<FromSource, Refusal> {
    let name = &s.name;
    if !ctx.crucible.is_some_and(|c| c.endpoints().enabled()) {
        return Err(refusal(Why::Unavailable, format!("This build of Kiln can't download {name} from its pack.")));
    }
    let changed = || refusal(Why::NotChecked, format!("Couldn't check {name}. Check for updates again."));
    let pack = s.source.as_ref().and_then(|x| x.crucible.as_ref()).ok_or_else(changed)?;
    let sha256 = s.candidate_identity.as_ref().and_then(|c| c.artifact_sha256.clone())
        .filter(|h| crate::release_binding::is_sha256_hex(h))
        .ok_or_else(|| refusal(Why::NoChecksum, format!("{name} comes without a checksum, so Kiln won't install it.")))?;
    Ok(FromSource {
        published: None,
        size: Some(pack.size),
        declared: None,
        source: Source::Crucible {
            pack_id: pack.pack_id.clone(),
            pack_name: pack.pack_name.clone(),
            version_id: pack.version_id.clone(),
            sha256,
            size: pack.size,
        },
    })
}

// ------------------------------------------------------------------------------------------------ data

/// The folders a mod's own data is in for this profile.
fn data_folders(ctx: &Ctx, profile: &Profile, games: &[Runtime], id: &str) -> Vec<PathBuf> {
    match profile.data_dir {
        DataDirMode::Profile => vec![ctx.dirs.profile(&profile.id).join("data").join(id)],
        DataDirMode::Shared => games.iter().map(|g| g.game.path.join(crate::paths::game::KILN).join("data").join(id)).collect(),
    }
}

/// Whether the folder holds more than `left` bytes. Links are not followed.
fn over(folder: &Path, left: &mut u64, depth: u32) -> bool {
    for e in std::fs::read_dir(folder).into_iter().flatten().flatten() {
        let Ok(meta) = e.metadata() else { continue };
        if meta.is_dir() {
            if depth < 32 && over(&e.path(), left, depth + 1) {
                return true;
            }
        } else if meta.is_file() {
            match left.checked_sub(meta.len()) {
                Some(n) => *left = n,
                None => return true,
            }
        }
    }
    false
}

fn data_too_big(ctx: &Ctx, profile: &Profile, games: &[Runtime], m: &ProfileMod) -> bool {
    data_folders(ctx, profile, games, &m.id).iter().any(|f| over(f, &mut { crate::updates::before::DATA_COPY_LIMIT }, 0))
}
