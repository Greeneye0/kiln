//! The dedicated servers the launcher manages, one [`ServerInstance`] each:
//! - **kilnctl** (Linux): a kilnctl instance file (`~/.config/kiln/instances/<name>.toml`), Wine with its own prefix,
//!   a SteamCMD install. kilnctl and the launcher manage the same instances.
//! - **steam**: a server the Steam client installed. Found in the Steam libraries; started without Steam with the
//!   Proton build and prefix Steam would use (proton.rs; no console window), stop with SIGINT, never while players
//!   are online.
//! - **windows**: the exe started directly on Windows, windowless; stop = the admin `save_now` op, then terminate.
//! - **remote**: another machine over SSH (kilnctl there when `remote.instance` is set).
//!
//! Launcher records live in `<data>/servers/<id>.json` (steam, windows, remote, renamed entries); kilnctl instances are
//! read from their files, Steam installs are detected. Ids: `^[a-z0-9][a-z0-9_-]{0,47}$`.

use crate::task::Progress;
use crate::{Error, ErrorCode, Result};
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum InstanceKind {
    Local,
    Remote,
}

/// How a server is run (ServerInstance `runner`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ServerRunner {
    /// kilnctl instance: Wine (GE-Proton) with its own prefix, SteamCMD install (Linux).
    #[default]
    Kilnctl,
    /// Installed by the Steam client (Proton on Linux), like the user's live server; the launcher starts it itself.
    Steam,
    /// The Windows exe, started directly.
    Windows,
    /// Another machine over SSH.
    Remote,
    /// A rented server at a game host, reached only through its file access (SFTP, FTPS, FTP): no process control,
    /// the host restarts it from its own panel (server::rented, crate::rented).
    Rented,
    /// A Kiln server image or kilnctl daemon on another machine, reached through its password-protected control port
    /// (docs/kiln/launcher/control-port.md; server::control_record, crate::control::client): status, start, stop, mods,
    /// backups and settings through `host.*` ops, Kiln.Admin over the port's WebSocket. Its files are the host's: the
    /// launcher never installs Kiln into it, creates, imports or deletes its folder.
    Control,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerInstance {
    /// kilnctl instance name, or the launcher record id.
    pub id: String,
    pub name: String,
    pub kind: InstanceKind,
    /// Server folder (local), None for remote.
    pub dir: Option<PathBuf>,
    /// The game's UDP port (= the query port: the game uses one port).
    pub port: u16,
    pub query_port: u16,
    /// kilnctl wine spec ("ge:...", "system", ...).
    pub wine: Option<String>,
    /// ask | verified-only | any
    pub policy: String,
    /// "kilnctl" | "launcher" | "remote" | "steam" (detected Steam install, no record yet)
    pub source: String,
    pub remote: Option<super::remote::RemoteSpec>,
    #[serde(default)]
    pub runner: ServerRunner,
    /// Wine prefix (kilnctl; Proton's `compatdata/2278520/pfx` for steam).
    #[serde(default)]
    pub prefix: Option<PathBuf>,
    /// Where tarball backups go (kilnctl's backup_dir; `<dir>.backups` otherwise).
    #[serde(default)]
    pub backup_dir: Option<PathBuf>,
    /// The kilnctl instance behind it.
    #[serde(default)]
    pub kilnctl: Option<String>,
    /// Seconds a stop waits for the save.
    #[serde(default = "d_stop_s")]
    pub stop_timeout_s: u64,
}

fn d_stop_s() -> u64 {
    90
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerSpec {
    pub id: String,
    pub name: String,
    pub dir: PathBuf,
    pub port: u16,
    /// Copy the game files from this install first (cp --reflink: free on btrfs/XFS); SteamCMD then only validates.
    #[serde(default)]
    pub reflink_from: Option<PathBuf>,
    #[serde(default)]
    pub policy: Option<String>,
    /// kilnctl wine spec (default: the newest GE-Proton, pinned).
    #[serde(default)]
    pub wine: Option<String>,
    /// Skip SteamCMD (the files are there already, e.g. reflinked from an up-to-date install). Default false.
    #[serde(default)]
    pub skip_steamcmd: bool,
    /// Finish a create that failed half way (the wizard's Try again): the id may name a server already when it is the
    /// one an earlier create of this spec left, in the same folder and not running ([`resumable`]); its instance file
    /// is kept and the rest runs again. Default false.
    #[serde(default)]
    pub resume: bool,
}

impl ServerInstance {
    /// The server folder; Err for a remote server.
    pub fn local_dir(&self) -> Result<&Path> {
        self.dir.as_deref().ok_or_else(|| Error::new(ErrorCode::Unsupported, format!("{} is a remote server", self.id)))
    }

    /// The kilnctl instance (kilnctl runner).
    #[cfg(feature = "server")]
    pub fn kilnctl_instance(&self) -> Result<Instance> {
        let name = self.kilnctl.as_deref().ok_or_else(|| Error::new(ErrorCode::Unsupported, format!("{} is not a kilnctl instance", self.id)))?;
        load(name)
    }

    /// Tarball backups folder.
    pub fn backups(&self) -> Option<PathBuf> {
        self.backup_dir.clone().or_else(|| self.dir.as_ref().map(|d| crate::util::with_suffix(d, ".backups")))
    }
}

/// `<data>/servers`.
pub fn registry_dir() -> Result<PathBuf> {
    Ok(crate::paths::DataDirs::locate()?.root.join("servers"))
}

fn record_file(id: &str) -> Result<PathBuf> {
    validate_name(id)?;
    Ok(registry_dir()?.join(format!("{id}.json")))
}

fn records() -> Vec<ServerInstance> {
    let Ok(dir) = registry_dir() else { return vec![] };
    let mut v: Vec<ServerInstance> = std::fs::read_dir(dir)
        .into_iter()
        .flatten()
        .flatten()
        .filter(|e| e.file_name().to_string_lossy().ends_with(".json"))
        .filter_map(|e| crate::util::read_json::<ServerInstance>(&e.path()).ok().flatten())
        .filter(|s| validate_name(&s.id).is_ok())
        .collect();
    v.sort_by(|a, b| a.id.cmp(&b.id));
    v
}

fn save_record(s: &ServerInstance) -> Result<()> {
    crate::util::write_json_atomic(&record_file(&s.id)?, s)
}

/// The name in enshrouded_server.json, else `fallback`.
fn display_name(dir: &Path, fallback: &str) -> String {
    super::game::read_config(&dir.join(super::game::CONFIG)).map(|c| c.name).ok().filter(|n| !n.trim().is_empty()).unwrap_or_else(|| fallback.to_string())
}

fn query_port_of(dir: &Path) -> u16 {
    super::game::read_config(&dir.join(super::game::CONFIG)).map(|c| c.query_port).unwrap_or(DEFAULT_PORT)
}

fn policy_of(dir: &Path) -> Policy {
    std::fs::read_to_string(dir.join("kiln/kiln.json"))
        .map(|text| crate::config::build_policy(&text, "server"))
        .unwrap_or_default()
}

/// The launcher's view of a kilnctl instance (the control port's kilnctl host uses it too, and every start of one).
pub fn from_kilnctl(i: &Instance) -> ServerInstance {
    ServerInstance {
        id: i.name.clone(),
        name: display_name(&i.dir, &i.name),
        kind: InstanceKind::Local,
        dir: Some(i.dir.clone()),
        port: i.query_port,
        query_port: i.query_port,
        wine: Some(i.wine.to_config()),
        policy: i.kiln.policy.as_str().into(),
        source: "kilnctl".into(),
        remote: None,
        runner: ServerRunner::Kilnctl,
        prefix: Some(i.prefix.clone()),
        backup_dir: Some(i.backup_dir.clone()),
        kilnctl: Some(i.name.clone()),
        stop_timeout_s: i.stop_timeout.as_secs(),
    }
}

/// A Steam-installed dedicated server (detected or recorded).
pub fn steam_instance(id: &str, dir: &Path, library: Option<&Path>) -> ServerInstance {
    // a library Steam does not list (a copied library, another root): the one the folder sits in
    let library = library.map(Path::to_path_buf).or_else(|| super::proton::library_of(dir));
    let prefix = library.map(|l| l.join("steamapps/compatdata").join(crate::SERVER_APP_ID.to_string()).join("pfx")).filter(|p| p.is_dir());
    let q = query_port_of(dir);
    ServerInstance {
        id: id.to_string(),
        name: display_name(dir, "Steam dedicated server"),
        kind: InstanceKind::Local,
        dir: Some(dir.to_path_buf()),
        port: q,
        query_port: q,
        wine: None,
        policy: policy_of(dir).as_str().into(),
        source: "steam".into(),
        remote: None,
        runner: ServerRunner::Steam,
        prefix,
        // never write next to a Steam library's install: backups go to <data>/backups/servers/<id>
        backup_dir: crate::paths::DataDirs::locate().ok().map(|d| d.backups().join("servers").join(id)),
        kilnctl: None,
        stop_timeout_s: 90,
    }
}

/// Steam libraries' EnshroudedServer installs.
fn detected_steam() -> Vec<(PathBuf, PathBuf)> {
    let mut out = Vec::new();
    for root in crate::steam::roots().unwrap_or_default() {
        for lib in crate::steam::libraries(&root).unwrap_or_default() {
            if let Ok(Some(m)) = crate::steam::app_manifest(&lib.path, crate::SERVER_APP_ID) {
                if m.install_dir.join(super::game::EXE).exists() {
                    out.push((m.install_dir.clone(), lib.path.clone()));
                }
            }
        }
    }
    out.sort();
    out.dedup();
    out
}

fn same_dir(a: &Path, b: &Path) -> bool {
    a == b || (a.canonicalize().ok().is_some() && a.canonicalize().ok() == b.canonicalize().ok())
}

/// Every server: kilnctl instances, launcher records, then Steam installs nobody recorded yet.
pub fn list() -> Result<Vec<ServerInstance>> {
    let mut out: Vec<ServerInstance> = Vec::new();
    #[cfg(feature = "server")]
    for n in names() {
        if let Ok(i) = load(&n) {
            out.push(from_kilnctl(&i));
        }
    }
    for r in records() {
        match out.iter_mut().find(|s| s.id == r.id) {
            // a record next to a kilnctl instance only renames it
            Some(s) => s.name = r.name,
            None => out.push(r),
        }
    }
    for (n, (dir, lib)) in detected_steam().into_iter().enumerate() {
        if out.iter().any(|s| s.dir.as_deref().is_some_and(|d| same_dir(d, &dir))) {
            continue;
        }
        let id = if n == 0 { "steam".to_string() } else { format!("steam-{}", n + 1) };
        if out.iter().any(|s| s.id == id) {
            continue;
        }
        out.push(steam_instance(&id, &dir, Some(&lib)));
    }
    Ok(out)
}

pub fn get(id: &str) -> Result<ServerInstance> {
    list()?.into_iter().find(|s| s.id == id).ok_or_else(|| Error::not_found(format!("No server '{id}'.")))
}

/// Writes the kilnctl instance file, copies the game files (reflink) when asked, runs SteamCMD, writes
/// enshrouded_server.json, creates the Wine prefix (Linux). Windows: a launcher record + SteamCMD. Kiln is deployed
/// afterwards (server_deploy).
pub fn create(spec: &ServerSpec, progress: &mut dyn Progress) -> Result<ServerInstance> {
    validate_name(&spec.id)?;
    if spec.name.trim().is_empty() || spec.name.len() > 64 {
        return Err(Error::invalid("server name: 1 to 64 characters"));
    }
    if spec.port < 1024 {
        return Err(Error::invalid(format!("port {} is below 1024", spec.port)));
    }
    if !spec.dir.is_absolute() {
        return Err(Error::invalid(format!("{} must be an absolute path", spec.dir.display())));
    }
    let resuming = match list()?.into_iter().find(|s| s.id == spec.id) {
        Some(s) if spec.resume => {
            resumable(&s, spec)?;
            true
        }
        Some(_) => return Err(Error::new(ErrorCode::AlreadyExists, format!("a server '{}' exists", spec.id))),
        None => false,
    };
    // a half-made server's folder holds the files its first try copied: the copy goes over them
    if !resuming && spec.dir.join(super::game::EXE).exists() && spec.reflink_from.is_some() {
        return Err(Error::new(ErrorCode::AlreadyExists, format!("{} already holds a server; import it instead", spec.dir.display())));
    }
    create_platform(spec, resuming, progress)
}

/// `existing` (the server the spec's id names) is one a create of `spec` can finish: what a create makes here (a kilnctl
/// instance; on Windows a launcher record), in the spec's folder, not running. Never a Steam library install, a remote
/// server or an imported folder of another kind.
pub(crate) fn resumable(existing: &ServerInstance, spec: &ServerSpec) -> Result<()> {
    let id = &spec.id;
    let made_here = if cfg!(windows) { existing.runner == ServerRunner::Windows } else { existing.runner == ServerRunner::Kilnctl };
    if existing.kind == InstanceKind::Remote || !made_here {
        return Err(Error::new(ErrorCode::AlreadyExists, format!("a server '{id}' exists (not one an install left half made)")));
    }
    if !existing.dir.as_deref().is_some_and(|d| same_dir(d, &spec.dir)) {
        let at = existing.dir.as_deref().map(|d| d.display().to_string()).unwrap_or_default();
        return Err(Error::new(ErrorCode::AlreadyExists, format!("a server '{id}' exists in {at}; trying again finishes one in the same folder only")));
    }
    if let Some(p) = super::run::pid_for_change(existing)? {
        return Err(Error::new(ErrorCode::Conflict, format!("{id} is running (pid {p})")));
    }
    Ok(())
}

#[cfg(all(unix, feature = "server"))]
fn create_platform(spec: &ServerSpec, resuming: bool, progress: &mut dyn Progress) -> Result<ServerInstance> {
    let file = instance_file(&spec.id);
    // trying again: the first try's instance file stays (its Wine was pinned then)
    let inst = if resuming && file.exists() {
        let inst = load(&spec.id)?;
        progress.report(Some(0.02), &format!("instance file {} (kept from the first try)", file.display()));
        inst
    } else {
        write_instance(spec, &file, progress)?
    };
    std::fs::create_dir_all(&inst.dir).map_err(crate::util::io_at(&inst.dir, "creating"))?;
    if let Some(src) = &spec.reflink_from {
        progress.report(Some(0.03), &format!("copying the game files from {} (reflink)", src.display()));
        reflink_copy(src, &inst.dir)?;
    }
    if !spec.skip_steamcmd {
        super::steamcmd::install(&inst.dir, &mut Scaled { inner: progress, from: 0.05, to: 0.8 })?;
    } else if !inst.exe().exists() {
        return Err(Error::not_found(format!("{} is missing and SteamCMD was skipped", inst.exe().display())));
    }
    progress.report(Some(0.82), "writing enshrouded_server.json");
    let cfg = inst.server_json();
    if !cfg.exists() {
        std::fs::write(&cfg, super::game::default_config(spec.name.trim(), spec.port)?).map_err(crate::util::io_at(&cfg, "writing"))?;
    }
    super::settings::set_name_port(&cfg, spec.name.trim(), spec.port)?;
    progress.report(Some(0.85), "creating the Wine prefix (wineboot)");
    super::run::make_prefix(&inst)?;
    progress.report(Some(1.0), &format!("server {} ready in {}", spec.id, inst.dir.display()));
    Ok(from_kilnctl(&inst))
}

/// The kilnctl instance file of a new server (the Wine pinned now), written before anything else: the server is listed
/// from then on, also when a later step fails.
#[cfg(all(unix, feature = "server"))]
fn write_instance(spec: &ServerSpec, file: &Path, progress: &mut dyn Progress) -> Result<Instance> {
    let home = crate::util::home();
    let mut wine = WineSpec::parse(spec.wine.as_deref().unwrap_or("ge"), &home)?;
    if wine == WineSpec::GeLatest {
        // pin the newest GE-Proton now (a later install must not swap the Wine under the prefix), as kilnctl init does
        let (n, _) = crate::wine::ge_installs(&home)
            .into_iter()
            .next()
            .ok_or_else(|| Error::new(ErrorCode::Unsupported, "no GE-Proton installed (see docs/kiln/kilnctl.md), or give a wine"))?;
        wine = WineSpec::Ge(n);
    }
    let policy = spec.policy.as_deref().and_then(Policy::parse).unwrap_or_default();
    let source = compiled_source();
    let prefix = crate::util::with_suffix(&spec.dir, ".pfx");
    let backup_dir = crate::util::with_suffix(&spec.dir, ".backups");
    let build = source.join("native/build");
    let text = render(&InitSpec {
        name: &spec.id,
        dir: &spec.dir,
        prefix: &prefix,
        wine: &wine,
        port: spec.port,
        backup_dir: &backup_dir,
        source: &source,
        build: &build,
        policy,
        samples: false,
    });
    let inst = parse(&spec.id, file, &text, &home)?;
    std::fs::create_dir_all(instances_dir())?;
    if file.exists() {
        return Err(Error::new(ErrorCode::AlreadyExists, format!("{} exists", file.display())));
    }
    std::fs::write(file, &text).map_err(crate::util::io_at(file, "writing"))?;
    progress.report(Some(0.02), &format!("instance file {}", file.display()));
    Ok(inst)
}

/// Windows: the launcher record is written last, so a create that fails half way leaves no server behind
/// (`resuming` changes nothing here).
#[cfg(not(all(unix, feature = "server")))]
fn create_platform(spec: &ServerSpec, resuming: bool, progress: &mut dyn Progress) -> Result<ServerInstance> {
    let _ = resuming;
    if !cfg!(windows) {
        return Err(Error::new(ErrorCode::Unsupported, "kiln-manage was built without the server feature"));
    }
    std::fs::create_dir_all(&spec.dir).map_err(crate::util::io_at(&spec.dir, "creating"))?;
    if !spec.skip_steamcmd {
        super::steamcmd::install(&spec.dir, &mut Scaled { inner: progress, from: 0.05, to: 0.9 })?;
    }
    let cfg = spec.dir.join(super::game::CONFIG);
    if !cfg.exists() {
        std::fs::write(&cfg, super::game::default_config(spec.name.trim(), spec.port)?).map_err(crate::util::io_at(&cfg, "writing"))?;
    }
    super::settings::set_name_port(&cfg, spec.name.trim(), spec.port)?;
    let s = windows_instance(&spec.id, spec.name.trim(), &spec.dir);
    save_record(&s)?;
    progress.report(Some(1.0), "done");
    Ok(s)
}

/// Lists the finished copy of `src` in `dir` (duplicate.rs, its last step): a kilnctl instance on Linux with the first
/// one's Wine, policy, stop time and environment (never its control port or prefix, and no variable that is a secret), a
/// launcher record on Windows.
#[cfg(all(unix, feature = "server"))]
pub(super) fn register_copy(src: &ServerInstance, id: &str, name: &str, dir: &Path, port: u16) -> Result<ServerInstance> {
    let home = crate::util::home();
    let own = src.kilnctl_instance().ok();
    let wine = match own.as_ref().map(|i| i.wine.clone()) {
        Some(w) if w != WineSpec::GeLatest => w,
        // pinned now, as a new server's is
        _ => crate::wine::ge_installs(&home).into_iter().next().map(|(n, _)| WineSpec::Ge(n)).ok_or_else(|| Error::new(ErrorCode::Unsupported, "no GE-Proton installed"))?,
    };
    let source = own.as_ref().map(|i| i.kiln.source.clone()).unwrap_or_else(compiled_source);
    let build = own.as_ref().map(|i| i.kiln.build.clone()).unwrap_or_else(|| source.join("native/build"));
    let mut text = render(&InitSpec {
        name: id,
        dir,
        prefix: &crate::util::with_suffix(dir, ".pfx"),
        wine: &wine,
        port,
        backup_dir: &crate::util::with_suffix(dir, ".backups"),
        source: &source,
        build: &build,
        policy: own.as_ref().map_or_else(|| policy_of(dir), |i| i.kiln.policy),
        samples: own.as_ref().is_some_and(|i| i.kiln.samples),
    });
    if let Some(i) = &own {
        text = text.replacen("\nstop_timeout = 90\n", &format!("\nstop_timeout = {}\n", i.stop_timeout.as_secs()), 1);
        for (k, v) in i.env.iter().filter(|(k, v)| crate::modpack::pack::secret_key(k).is_none() && crate::modpack::pack::secret_shape(v).is_none()) {
            text.push_str(&format!("{} = {}\n", q(k), q(v)));
        }
    }
    let file = instance_file(id);
    let inst = parse(id, &file, &text, &home)?;
    std::fs::create_dir_all(instances_dir())?;
    // a file of that name nobody could read is not in the list, and it is somebody's
    let mut new = std::fs::File::options().write(true).create_new(true).open(&file).map_err(crate::util::io_at(&file, "creating"))?;
    if let Err(e) = std::io::Write::write_all(&mut new, text.as_bytes()) {
        let _ = std::fs::remove_file(&file);
        return Err(crate::util::io_at(&file, "writing")(e));
    }
    debug_assert_eq!(display_name(dir, id), name);
    Ok(from_kilnctl(&inst))
}

#[cfg(not(all(unix, feature = "server")))]
pub(super) fn register_copy(_src: &ServerInstance, id: &str, name: &str, dir: &Path, _port: u16) -> Result<ServerInstance> {
    if !cfg!(windows) {
        return Err(Error::new(ErrorCode::Unsupported, "kiln-manage was built without the server feature"));
    }
    let s = windows_instance(id, name, dir);
    save_record(&s)?;
    Ok(s)
}

/// A server folder run as a Windows server (the exe started directly): a launcher record, or `kilnctl supervise`.
pub fn windows_instance(id: &str, name: &str, dir: &Path) -> ServerInstance {
    let q = query_port_of(dir);
    ServerInstance {
        id: id.into(),
        name: name.into(),
        kind: InstanceKind::Local,
        dir: Some(dir.to_path_buf()),
        port: q,
        query_port: q,
        wine: None,
        policy: policy_of(dir).as_str().into(),
        source: "launcher".into(),
        remote: None,
        runner: ServerRunner::Windows,
        prefix: None,
        backup_dir: Some(crate::util::with_suffix(dir, ".backups")),
        kilnctl: None,
        stop_timeout_s: 90,
    }
}

/// `cp -a --reflink=always` of the install's entries (not its instance files: config, saves, logs, Kiln).
#[cfg(unix)]
#[cfg_attr(not(feature = "server"), allow(dead_code))]
fn reflink_copy(src: &Path, dst: &Path) -> Result<()> {
    let src = src.canonicalize().map_err(crate::util::io_at(src, "reading"))?;
    if !src.join(super::game::EXE).exists() {
        return Err(Error::invalid(format!("{} has no {}", src.display(), super::game::EXE)));
    }
    let d = dst.canonicalize().unwrap_or_else(|_| dst.to_path_buf());
    if d.starts_with(&src) || src.starts_with(&d) {
        return Err(Error::invalid("source and target overlap"));
    }
    const SKIP: &[&str] = &["kiln", "savegame", "logs", "dinput8.dll", "enshrouded_server.json", "backup", "shroudforge"];
    let mut entries: Vec<PathBuf> = std::fs::read_dir(&src)?.flatten().filter(|e| !SKIP.contains(&e.file_name().to_string_lossy().as_ref())).map(|e| e.path()).collect();
    entries.sort();
    let st = crate::hostenv::command("cp").args(["-a", "--reflink=always"]).args(&entries).arg(dst).status()?;
    if !st.success() {
        return Err(Error::new(ErrorCode::Io, format!("cp --reflink=always failed ({st}); source and target must be on the same btrfs/XFS filesystem")));
    }
    Ok(())
}

#[cfg(not(unix))]
#[allow(dead_code)]
fn reflink_copy(_src: &Path, _dst: &Path) -> Result<()> {
    Err(Error::new(ErrorCode::Unsupported, "reflink copies need Linux (btrfs/XFS)"))
}

/// Adopts an existing server folder: a Steam library install becomes a steam record, a folder of its own a kilnctl
/// instance (Linux; prefix `<dir>.pfx`) or a windows record.
pub fn import(dir: &Path, name: &str) -> Result<ServerInstance> {
    if !dir.join(super::game::EXE).exists() {
        return Err(Error::invalid(format!("{} has no {}", dir.display(), super::game::EXE)));
    }
    if let Some(s) = list()?.into_iter().find(|s| s.dir.as_deref().is_some_and(|d| same_dir(d, dir)) && s.source != "steam") {
        return Err(Error::new(ErrorCode::AlreadyExists, format!("{} is server '{}' already", dir.display(), s.id)));
    }
    let base: String = name.to_ascii_lowercase().chars().map(|c| if c.is_ascii_alphanumeric() { c } else { '-' }).collect::<String>().trim_matches('-').chars().take(40).collect();
    let base = if base.is_empty() { "server".to_string() } else { base };
    let taken: Vec<String> = list()?.into_iter().map(|s| s.id).collect();
    let mut id = base.clone();
    let mut n = 2;
    while taken.contains(&id) {
        id = format!("{base}-{n}");
        n += 1;
    }
    let lib = detected_steam().into_iter().find(|(d, _)| same_dir(d, dir)).map(|(_, l)| l);
    let s = if lib.is_some() || in_steam_library(dir) {
        let mut s = steam_instance(&id, dir, lib.as_deref());
        s.source = "launcher".into();
        s.name = name.trim().to_string();
        s
    } else if cfg!(windows) {
        windows_instance(&id, name.trim(), dir)
    } else {
        return import_kilnctl(&id, dir, name);
    };
    save_record(&s)?;
    Ok(s)
}

#[cfg(all(unix, feature = "server"))]
fn import_kilnctl(id: &str, dir: &Path, name: &str) -> Result<ServerInstance> {
    let home = crate::util::home();
    let (n, _) = crate::wine::ge_installs(&home).into_iter().next().ok_or_else(|| Error::new(ErrorCode::Unsupported, "no GE-Proton installed"))?;
    let wine = WineSpec::Ge(n);
    let source = compiled_source();
    let prefix = crate::util::with_suffix(dir, ".pfx");
    let text = render(&InitSpec {
        name: id,
        dir,
        prefix: &prefix,
        wine: &wine,
        port: query_port_of(dir),
        backup_dir: &crate::util::with_suffix(dir, ".backups"),
        source: &source,
        build: &source.join("native/build"),
        policy: policy_of(dir),
        samples: false,
    });
    let file = instance_file(id);
    let inst = parse(id, &file, &text, &home)?;
    std::fs::create_dir_all(instances_dir())?;
    std::fs::write(&file, &text).map_err(crate::util::io_at(&file, "writing"))?;
    let mut s = from_kilnctl(&inst);
    if !name.trim().is_empty() && name.trim() != s.name {
        s.name = name.trim().to_string();
        save_record(&s)?;
    }
    Ok(s)
}

#[cfg(not(all(unix, feature = "server")))]
fn import_kilnctl(_id: &str, _dir: &Path, _name: &str) -> Result<ServerInstance> {
    Err(Error::new(ErrorCode::Unsupported, "kilnctl instances need Linux and the server feature"))
}

/// What [`remove`] deletes with `delete_files`: the server's folder, and of its prefix and backup folder only what is the
/// server's own. Even a default backup folder may hold backups for a server no longer registered. Only backups with
/// this server's complete name go
/// (`<id>-savegame-<stamp>.tar.gz`, `<id>-before-mods-off/`) and the folder itself only when nothing else is left in it,
/// and a prefix it names stays. Nothing is deleted when another server keeps its folder, prefix, backups or world here.
/// Never a folder in a Steam library (any `steamapps` in the path, either slash, any case).
pub(crate) fn delete_own_files(s: &ServerInstance, dir: &Path, others: &[ServerInstance]) -> Result<()> {
    if s.runner == ServerRunner::Steam || in_steam_library(dir) {
        return Err(Error::new(ErrorCode::Refused, "a Steam install is removed through Steam, not here"));
    }
    let mut protected = Vec::new();
    for o in others.iter().filter(|o| o.id != s.id && o.dir.is_some()) {
        // A world may live outside its server folder, including in another
        // server's prefix. Resolve it before removing anything, while links work.
        let save = super::reset::world_save_dir(o).map_err(|e| Error::new(e.code,
            format!("Kiln can't tell where {} keeps its world, so nothing was deleted: {}", o.name, e.message)))?;
        for path in [o.dir.clone(), o.prefix.clone(), o.backups()].into_iter().flatten() {
            protected.push((o, path, false));
        }
        // A world owns its contents too, even when only a subfolder would go.
        protected.push((o, save, true));
    }
    let user_of = |p: &Path| protected.iter()
        .find(|(_, q, world)| within(q, p) || (*world && within(p, q)))
        .map(|(o, _, _)| *o);
    if let Some(o) = user_of(dir) {
        return Err(Error::new(ErrorCode::Refused, format!("Removing {} would delete files of {}. Nothing was deleted.", dir.display(), o.name)));
    }
    let remove = |p: &Path| std::fs::remove_dir_all(p).map_err(crate::util::io_at(p, "deleting"));
    let prefix = s.prefix.as_deref().filter(|p| *p == crate::util::with_suffix(dir, ".pfx")
        && p.is_dir() && user_of(p).is_none() && !in_steam_library(p));
    // A recursive removal must not bypass the checks for what stays.
    let keep = |p: &Path| Error::new(ErrorCode::Refused, format!(
        "Removing this server would also delete {}. Move it out of the folder first. Nothing was deleted.", p.display()));
    if prefix.is_none() && let Some(p) = s.prefix.as_deref() && p.is_dir() && within(p, dir) {
        return Err(keep(p));
    }
    let mut owned = Vec::new();
    let backups = s.backups().filter(|b| b.is_dir());
    let nested = backups.as_ref().is_some_and(|b| within(b, dir) || prefix.is_some_and(|p| within(b, p)));
    let backups = match backups {
        Some(b) if in_steam_library(&b) => {
            if nested { return Err(keep(&b)); }
            None
        }
        other => other,
    };
    if let Some(b) = &backups {
        // Even a default folder may still hold another server's copies after
        // its record was removed. Never infer ownership from the folder alone.
        for e in std::fs::read_dir(b).map_err(crate::util::io_at(b, "reading"))? {
            let e = e.map_err(crate::util::io_at(b, "reading"))?;
            let p = e.path();
            if let Some(name) = e.file_name().to_str().filter(|n| own_backup(&s.id, n)) {
                let meta = p.symlink_metadata().map_err(crate::util::io_at(&p, "reading"))?;
                if !crate::util::is_link_path(&p, &meta) && user_of(&p).is_none()
                    && (if name.ends_with(".tar.gz") { meta.is_file() } else { meta.is_dir() })
                {
                    owned.push((p, meta.is_dir()));
                    continue;
                }
            }
            if nested {
                return Err(keep(&p));
            }
        }
    }
    if dir.is_dir() {
        remove(dir)?;
    }
    if let Some(p) = prefix {
        remove(p)?;
    }
    for (p, folder) in owned {
        if !p.exists() { continue; }
        if folder {
            remove(&p)?;
        } else {
            std::fs::remove_file(&p).map_err(crate::util::io_at(&p, "deleting"))?;
        }
    }
    if let Some(b) = backups && user_of(&b).is_none() {
        let _ = std::fs::remove_dir(b); // only when empty
    }
    Ok(())
}

/// Whether `p` is `folder` or lies in it, through links as well.
fn within(p: &Path, folder: &Path) -> bool {
    p.starts_with(folder) || crate::util::lasting_path(p).starts_with(crate::util::lasting_path(folder))
}

/// A backup of server `id` by its name in a backup folder: `<id>-savegame-<stamp>[-n].tar.gz` (the stamp starts with
/// its year) or `<id>-before-mods-off`. Server `a`'s never match server `a-b`'s.
fn own_backup(id: &str, name: &str) -> bool {
    if name == format!("{id}-before-mods-off") {
        return true;
    }
    let Some(stamp) = name.strip_prefix(&format!("{id}-savegame-")).and_then(|n| n.strip_suffix(".tar.gz")) else {
        return false;
    };
    let Some((date, time)) = stamp.split_once('-') else { return false };
    let Some((time, suffix)) = time.split_once('Z') else { return false };
    let digits = |s: &str| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit());
    date.len() == 8 && digits(date) && time.len() == 6 && digits(time)
        && (suffix.is_empty() || suffix.strip_prefix('-').is_some_and(digits))
}

/// Whether `p` is in a Steam library: a `steamapps` folder anywhere in it (either slash, any case).
pub(crate) fn in_steam_library(p: &Path) -> bool {
    let steam = |path: &Path| path.to_string_lossy().split(['/', '\\']).any(|c| c.eq_ignore_ascii_case("steamapps"));
    steam(p) || steam(&crate::util::lasting_path(p))
}

/// Forgets a server (its record or kilnctl instance file). `delete_files` also deletes its folder and what of its prefix
/// and backups is its own ([`delete_own_files`]; never a Steam library's install, never while it runs).
pub fn remove(id: &str, delete_files: bool) -> Result<()> {
    let s = get(id)?;
    // a rented server: what this PC keeps for it goes first (refused while a change to it runs); nothing on the host
    if s.runner == ServerRunner::Rented {
        if delete_files {
            return Err(Error::new(ErrorCode::Refused, "The launcher never deletes a rented server's files: remove it from the launcher only."));
        }
        super::rented::forget_files(id)?;
    }
    // a control-port server: its connection record goes (the launcher forgets the kept password itself); the server
    // and its files stay where they are
    if s.runner == ServerRunner::Control {
        if delete_files {
            return Err(Error::new(ErrorCode::Refused, "The launcher never deletes a remote Kiln server's files: remove it from the launcher only."));
        }
        super::control_record::forget_files(id)?;
    }
    super::run::check_local(&s)?;
    if super::run::status(&s).map(|st| st.pid.is_some()).unwrap_or(false) {
        return Err(Error::new(ErrorCode::Conflict, format!("{id} is running; stop it first")));
    }
    if delete_files {
        delete_own_files(&s, s.local_dir()?, &list()?)?;
    }
    if let Some(name) = &s.kilnctl {
        let f = instance_file(name);
        if f.exists() {
            std::fs::remove_file(&f).map_err(crate::util::io_at(&f, "deleting"))?;
        }
    }
    if let Ok(f) = record_file(id) {
        if f.exists() {
            std::fs::remove_file(&f).map_err(crate::util::io_at(&f, "deleting"))?;
        }
    }
    // the run record of its last run (adopt.rs): a later server with this id starts with none
    super::adopt::forget(&s);
    Ok(())
}

/// Adds or replaces a launcher record (remote servers, renames).
pub fn record(s: &ServerInstance) -> Result<()> {
    if let Some(r) = &s.remote {
        r.validate()?;
    }
    save_record(s)
}

/// Maps a sub-step's 0..1 into `from..to`.
pub struct Scaled<'a> {
    pub inner: &'a mut dyn Progress,
    pub from: f32,
    pub to: f32,
}

impl Progress for Scaled<'_> {
    fn report(&mut self, fraction: Option<f32>, message: &str) {
        self.inner.report(fraction.map(|f| self.from + f.clamp(0.0, 1.0) * (self.to - self.from)), message)
    }
    fn stage(&mut self, id: &str) {
        self.inner.stage(id);
    }
    fn canceled(&self) -> bool {
        self.inner.canceled()
    }
}

// ---- kilnctl instance files -----------------------------
// `~/.config/kiln/instances/<name>.toml` (`$XDG_CONFIG_HOME` respected). Parsing and rendering need the `server`
// feature (toml); the types are always there.

use crate::wine::WineSpec;
use std::collections::BTreeMap;
use std::time::Duration;

/// The game's default query port.
pub const DEFAULT_PORT: u16 = 15637;

pub use crate::config::BuildPolicy as Policy;


#[cfg(feature = "server")]
#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
struct Raw {
    dir: String,
    prefix: Option<String>,
    #[serde(default = "d_wine")]
    wine: String,
    #[serde(default = "d_port")]
    query_port: u16,
    backup_dir: Option<String>,
    /// Until 0.2.0-dev.33.33 it refused a start without /dev/ntsync. Files still have it; nothing reads it.
    #[serde(default, rename = "require_ntsync")]
    _require_ntsync: Option<bool>,
    #[serde(default = "d_stop")]
    stop_timeout: u64,
    #[serde(default)]
    kiln: RawKiln,
    #[serde(default)]
    env: BTreeMap<String, String>,
    /// (0.2.0-dev.31.31) The SteamCMD of this instance (the program or its folder); absent: `steamcmd` on PATH.
    steamcmd: Option<String>,
    /// (0.2.0-dev.33.3) The control port's TCP port.
    control_port: Option<u16>,
}

#[cfg(feature = "server")]
#[derive(Debug, Default, Deserialize)]
#[serde(deny_unknown_fields)]
struct RawKiln {
    source: Option<String>,
    build: Option<String>,
    #[serde(default)]
    policy: Policy,
    #[serde(default)]
    policy_explicit: bool,
    #[serde(default)]
    samples: bool,
}

#[cfg(feature = "server")]
fn d_wine() -> String {
    "ge".into()
}
#[cfg(feature = "server")]
fn d_port() -> u16 {
    DEFAULT_PORT
}
#[cfg(feature = "server")]
fn d_stop() -> u64 {
    90
}

/// The Kiln an instance deploys.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Kiln {
    /// Kiln source tree: tools/deploy-server.sh, sigdb/, tools/sigport/sigdb_check.py.
    pub source: PathBuf,
    /// Kiln build output (`KILN_OUT`).
    pub build: PathBuf,
    pub policy: Policy,
    pub policy_explicit: bool,
    pub samples: bool,
}

/// A kilnctl instance file, parsed and validated.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Instance {
    pub name: String,
    pub file: PathBuf,
    pub dir: PathBuf,
    pub prefix: PathBuf,
    pub wine: WineSpec,
    pub query_port: u16,
    pub backup_dir: PathBuf,
    pub stop_timeout: Duration,
    pub kiln: Kiln,
    pub env: BTreeMap<String, String>,
    /// (0.2.0-dev.31.31) `steamcmd = "..."`: the SteamCMD kilnctl runs for this instance (an absolute path to the program or
    /// its folder; kiln_manage::server::steamcmd::check_program when kilnctl uses it); None: `steamcmd` on PATH.
    pub steamcmd: Option<PathBuf>,
    /// (0.2.0-dev.33.3) `control_port = N`: the control port's TCP port (`kilnctl control enable`;
    /// docs/kiln/launcher/control-port.md section 9). `kilnctl run` passes it to the game as `KILN_CONTROL_PORT`.
    pub control_port: Option<u16>,
}

impl Instance {
    pub fn exe(&self) -> PathBuf {
        self.dir.join(super::game::EXE)
    }
    pub fn server_json(&self) -> PathBuf {
        self.dir.join(super::game::CONFIG)
    }
    pub fn unit(&self) -> String {
        format!("kiln@{}.service", self.name)
    }
    /// Output of `kilnctl run` when started with `kilnctl start` (not systemd).
    pub fn run_log(&self) -> PathBuf {
        crate::util::state_dir().join(format!("{}.run.log", self.name))
    }
}

pub fn instances_dir() -> PathBuf {
    crate::util::config_dir().join("instances")
}

pub fn instance_file(name: &str) -> PathBuf {
    instances_dir().join(format!("{name}.toml"))
}

/// Instance names double as systemd instance names (`kiln@<name>`) and file names.
pub fn validate_name(name: &str) -> Result<()> {
    let ok = !name.is_empty()
        && name.len() <= 48
        && name.bytes().next().is_some_and(|b| b.is_ascii_lowercase() || b.is_ascii_digit())
        && name.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-' || b == b'_');
    if !ok {
        return Err(Error::invalid(format!("instance name {name:?}: use 1-48 of [a-z0-9_-], starting with a letter or digit")));
    }
    Ok(())
}

/// The Kiln tree this crate was built from (default `kiln.source`). A release build (`KILN_RELEASE_BUILD` set while
/// compiling, tools/release) knows no tree: the build machine's path would mean nothing elsewhere.
pub fn compiled_source() -> PathBuf {
    const TREE: &str = match option_env!("KILN_RELEASE_BUILD") {
        Some(_) => "",
        None => env!("CARGO_MANIFEST_DIR"),
    };
    if TREE.is_empty() {
        return PathBuf::new();
    }
    let p = Path::new(TREE).join("../..");
    p.canonicalize().unwrap_or(p)
}

/// Kilnctl manages its own SteamCMD installs; a Steam client library (or Proton prefix) belongs to the client.
#[cfg(feature = "server")]
fn in_steam_client_library(p: &Path) -> bool {
    let s = format!("{}/", p.display());
    s.contains("/steamapps/common/") || s.contains("/steamapps/compatdata/")
}

#[cfg(feature = "server")]
fn bad(message: String) -> Error {
    Error::invalid(message)
}

#[cfg(feature = "server")]
pub fn parse(name: &str, file: &Path, text: &str, home: &Path) -> Result<Instance> {
    use crate::util::{clean, expand, with_suffix};
    validate_name(name)?;
    let raw: Raw = toml::from_str(text).map_err(|e| Error::new(crate::ErrorCode::Parse, format!("parsing {}: {e}", file.display())))?;
    let abs = |what: &str, s: &str| -> Result<PathBuf> {
        let p = expand(s, home);
        if !p.is_absolute() {
            return Err(bad(format!("{what} must be an absolute path (or ~/...), not {s:?}")));
        }
        Ok(clean(&p))
    };
    let dir = abs("dir", &raw.dir)?;
    let prefix = match &raw.prefix {
        Some(p) => abs("prefix", p)?,
        None => with_suffix(&dir, ".pfx"),
    };
    let backup_dir = match &raw.backup_dir {
        Some(p) => abs("backup_dir", p)?,
        None => with_suffix(&dir, ".backups"),
    };
    // empty = not set: a released launcher has no source tree (compiled_source() is empty there), and only kilnctl's
    // source-tree commands (deploy from a build, gate, sigdb check) need one
    let set = |v: &Option<String>| v.as_deref().map(str::trim).filter(|s| !s.is_empty()).map(str::to_owned);
    let source = match set(&raw.kiln.source) {
        Some(p) => abs("kiln.source", &p)?,
        None => compiled_source(),
    };
    let build = match set(&raw.kiln.build) {
        Some(p) => abs("kiln.build", &p)?,
        None if source.as_os_str().is_empty() => PathBuf::new(),
        None => source.join("native/build"),
    };
    if dir == prefix {
        return Err(bad("dir and prefix are the same folder".into()));
    }
    for (what, p) in [("dir", &dir), ("prefix", &prefix)] {
        if in_steam_client_library(p) {
            return Err(bad(format!(
                "{what} {} is inside a Steam client library; kilnctl manages its own SteamCMD install and prefix \
                 (pick a folder outside steamapps/)",
                p.display()
            )));
        }
    }
    if raw.query_port < 1024 {
        return Err(bad(format!("query_port {} is below 1024", raw.query_port)));
    }
    if let Some(p) = raw.control_port
        && p < 1024
    {
        return Err(bad(format!("control_port {p} is below 1024")));
    }
    if !(10..=900).contains(&raw.stop_timeout) {
        return Err(bad(format!("stop_timeout {} s: use 10-900", raw.stop_timeout)));
    }
    for (k, v) in &raw.env {
        let valid = k.bytes().next().is_some_and(|b| b.is_ascii_alphabetic() || b == b'_')
            && k.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_');
        if !valid {
            return Err(bad(format!("[env] key {k:?} is not a variable name")));
        }
        match k.as_str() {
            "WINEPREFIX" => return Err(bad("[env] cannot set WINEPREFIX; use prefix = \"...\"".into())),
            "WINEDLLOVERRIDES" => crate::wine::check_mscoree(v)?,
            _ => {}
        }
    }
    // an absolute path; whether SteamCMD is there is checked when kilnctl runs it (the launcher lists the instance anyway)
    let steamcmd = match set(&raw.steamcmd) {
        Some(p) => Some(abs("steamcmd", &p)?),
        None => None,
    };
    Ok(Instance {
        name: name.to_string(),
        file: file.to_path_buf(),
        dir,
        prefix,
        wine: WineSpec::parse(&raw.wine, home)?,
        query_port: raw.query_port,
        backup_dir,
        stop_timeout: Duration::from_secs(raw.stop_timeout),
        kiln: Kiln {
            source, build,
            policy: match raw.kiln.policy {
                Policy::VerifiedOnly if !raw.kiln.policy_explicit => Policy::Ask,
                policy => policy,
            },
            policy_explicit: raw.kiln.policy_explicit,
            samples: raw.kiln.samples,
        },
        env: raw.env,
        steamcmd,
        control_port: raw.control_port,
    })
}

/// (0.2.0-dev.33.3) Sets or clears `control_port` in an instance file, keeping every other line (`kilnctl control
/// enable|disable`). The file is parsed again before it is written.
#[cfg(feature = "server")]
pub fn set_control_port(name: &str, port: Option<u16>) -> Result<Instance> {
    let inst = load(name)?;
    let text = std::fs::read_to_string(&inst.file).map_err(crate::util::io_at(&inst.file, "reading"))?;
    let out = with_control_port(&text, port);
    let parsed = parse(name, &inst.file, &out, &crate::util::home())?;
    if out != text {
        crate::util::write_atomic(&inst.file, out.as_bytes())?;
    }
    Ok(parsed)
}

/// The instance file's text with `control_port` set (before the first table, where top-level keys go) or removed.
pub fn with_control_port(text: &str, port: Option<u16>) -> String {
    let mut lines: Vec<String> = Vec::new();
    let mut in_table = false;
    let mut placed = port.is_none();
    for line in text.lines() {
        let t = line.trim_start();
        if t.starts_with('[') {
            if !placed {
                lines.push(format!("control_port = {}", port.unwrap_or_default()));
                placed = true;
            }
            in_table = true;
        }
        let key = t.split('=').next().map(str::trim);
        if !in_table && key == Some("control_port") {
            continue;
        }
        lines.push(line.to_string());
    }
    if !placed {
        lines.push(format!("control_port = {}", port.unwrap_or_default()));
    }
    let mut out = lines.join("\n");
    out.push('\n');
    out
}

#[cfg(feature = "server")]
pub fn load(name: &str) -> Result<Instance> {
    validate_name(name)?;
    let file = instance_file(name);
    let text = std::fs::read_to_string(&file).map_err(|e| {
        let base = Error::from(e);
        Error::new(
            base.code,
            format!(
                "no instance {name:?}: cannot read {} (create it with kilnctl init {name} --dir <dir>): {}",
                file.display(),
                base.message
            ),
        )
    })?;
    parse(name, &file, &text, &crate::util::home())
}

/// Names of all instance files (kilnctl's `config::list`).
pub fn names() -> Vec<String> {
    let mut v: Vec<String> = std::fs::read_dir(instances_dir())
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|e| e.file_name().to_str()?.strip_suffix(".toml").map(str::to_string))
        .filter(|n| validate_name(n).is_ok())
        .collect();
    v.sort();
    v
}

#[cfg(feature = "server")]
fn q(s: &str) -> String {
    toml::Value::String(s.to_string()).to_string()
}

#[cfg(feature = "server")]
fn qp(p: &Path) -> String {
    q(&p.display().to_string())
}

/// What `kilnctl init` writes.
pub struct InitSpec<'a> {
    pub name: &'a str,
    pub dir: &'a Path,
    pub prefix: &'a Path,
    pub wine: &'a WineSpec,
    pub port: u16,
    pub backup_dir: &'a Path,
    pub source: &'a Path,
    pub build: &'a Path,
    pub policy: Policy,
    pub samples: bool,
}

/// The instance file `kilnctl init` writes (every setting spelled out, with comments).
#[cfg(feature = "server")]
pub fn render(s: &InitSpec) -> String {
    format!(
        r#"# kilnctl instance "{name}" (docs/kiln/kilnctl.md)

# Server folder (enshrouded_server.exe), installed and updated with SteamCMD
dir = {dir}
# Wine prefix of this instance (kilnctl prefix {name} creates it)
prefix = {prefix}
# Wine: "ge" (newest GE-Proton), "ge:<GE-Proton folder name or path>" (pinned), "system" (wine on PATH),
# or the path of a wine binary with its wineserver next to it
wine = {wine}
# UDP query port; must match queryPort in enshrouded_server.json
query_port = {port}
# Timestamped savegame tars (kilnctl backup, kilnctl update)
backup_dir = {backup}
# Seconds kilnctl stop waits for the server to save and exit
stop_timeout = 90

[kiln]
# Kiln source tree (tools/deploy-server.sh, sigdb/, tools/sigport/sigdb_check.py)
{source}
# Kiln build output (KILN_OUT) that kilnctl deploy lays out
{build}
# "ask": warn and continue (default); "verified-only": stay idle on unverified builds; "any": allow all builds
policy = "{policy}"{policy_marker}
# Also deploy the sample mod and native plugin
samples = {samples}

# Extra environment for every Wine call (WINEDEBUG, KILN_DISABLE, ...). WINEPREFIX comes from prefix above;
# WINEDLLOVERRIDES defaults to "{overrides}" and must never disable mscoree.
[env]
"#,
        name = s.name,
        dir = qp(s.dir),
        prefix = qp(s.prefix),
        wine = q(&s.wine.to_config()),
        port = s.port,
        backup = qp(s.backup_dir),
        // a released launcher knows no source tree: the keys stay commented out (the launcher installs Kiln from its
        // runtime bundles; only kilnctl's source-tree commands need them)
        source = if s.source.as_os_str().is_empty() { "# source = \"<a Kiln source tree>\"".to_owned() } else { format!("source = {}", qp(s.source)) },
        build = if s.source.as_os_str().is_empty() || s.build.as_os_str().is_empty() {
            "# build = \"<its build output>\"".to_owned()
        } else {
            format!("build = {}", qp(s.build))
        },
        policy = s.policy.as_str(),
        policy_marker = if s.policy != Policy::Ask { "\npolicy_explicit = true" } else { "" },
        samples = s.samples,
        overrides = crate::wine::DLL_OVERRIDES,
    )
}

/// A TOML basic string (`"..."`), for callers that append keys to a rendered file.
#[cfg(feature = "server")]
pub fn toml_str(s: &str) -> String {
    q(s)
}

#[cfg(all(test, feature = "server"))]
mod control_port_tests {
    use super::*;

    #[test]
    fn control_port_is_set_and_cleared_before_the_tables() {
        // an absolute dir on either system (parse checks it)
        let dir = if cfg!(windows) { "C:/srv/e" } else { "/srv/e" };
        let text = format!("dir = \"{dir}\"\nquery_port = 15637\n\n[kiln]\npolicy = \"ask\"\n");
        let text = text.as_str();
        let set = with_control_port(text, Some(16000));
        assert_eq!(set, format!("dir = \"{dir}\"\nquery_port = 15637\n\ncontrol_port = 16000\n[kiln]\npolicy = \"ask\"\n"));
        let home = std::path::Path::new("/home/x");
        let i = parse("e", std::path::Path::new("/x/e.toml"), &set, home).unwrap();
        assert_eq!(i.control_port, Some(16000));
        let again = with_control_port(&set, Some(16001));
        assert_eq!(again.matches("control_port").count(), 1);
        let cleared = with_control_port(&set, None);
        assert!(!cleared.contains("control_port"));
        assert_eq!(parse("e", std::path::Path::new("/x/e.toml"), &cleared, home).unwrap().control_port, None);
        assert!(parse("e", std::path::Path::new("/x/e.toml"), &with_control_port(text, Some(80)), home).is_err());
        // no table: at the end
        assert_eq!(with_control_port(&format!("dir = \"{dir}\"\n"), Some(16000)), format!("dir = \"{dir}\"\ncontrol_port = 16000\n"));
    }
}

#[cfg(test)]
mod delete_tests {
    use super::*;
    use std::path::PathBuf;

    fn scratch(what: &str) -> PathBuf {
        std::env::temp_dir().join(format!("kiln-{what}-{}", crate::util::uuid_v4().unwrap()))
    }

    /// A server folder under `root` run by `runner` (no files of the game: only deleting is checked here).
    fn fake_instance(root: &Path, runner: ServerRunner) -> ServerInstance {
        let dir = root.join("server");
        std::fs::create_dir_all(dir.join("logs")).unwrap();
        ServerInstance {
            id: "local".into(), name: "Fake server".into(), kind: InstanceKind::Local, dir: Some(dir), port: 15637, query_port: 15637,
            wine: None, policy: "any".into(), source: "launcher".into(), remote: None, runner, prefix: None, backup_dir: None,
            kilnctl: None, stop_timeout_s: 90,
        }
    }

    #[test]
    fn review_external_world_is_protected_during_removal() {
        let root = scratch("external-world");
        let a = fake_instance(&root.join("one"), ServerRunner::Kilnctl);
        let mut b = fake_instance(&root.join("two"), ServerRunner::Kilnctl);
        b.id = "b".into();
        let world = a.local_dir().unwrap().join("second");
        std::fs::create_dir_all(&world).unwrap();
        std::fs::write(world.join("world"), b"other").unwrap();
        std::fs::write(b.local_dir().unwrap().join(super::super::game::CONFIG),
            serde_json::json!({"saveDirectory": world}).to_string()).unwrap();
        assert!(delete_own_files(&a, a.local_dir().unwrap(), &[b]).is_err());
        assert!(world.join("world").is_file());
        std::fs::remove_dir_all(root).unwrap();
    }

    /// Another server whose settings can't be read may keep its world anywhere: the refusal names that server.
    #[test]
    fn a_server_with_unreadable_settings_is_named_when_nothing_is_deleted() {
        let root = scratch("unreadable-other");
        let a = fake_instance(&root.join("one"), ServerRunner::Kilnctl);
        let mut b = fake_instance(&root.join("two"), ServerRunner::Kilnctl);
        b.id = "b".into();
        b.name = "Second".into();
        std::fs::write(b.local_dir().unwrap().join(super::super::game::CONFIG), b"{").unwrap();
        let e = delete_own_files(&a, a.local_dir().unwrap(), &[b]).unwrap_err();
        assert!(e.message.contains("Second") && e.message.contains(super::super::game::CONFIG), "{}", e.message);
        assert!(a.local_dir().unwrap().join("logs").is_dir());
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn review_nested_backups_survive_recursive_removal() {
        for below_prefix in [false, true] {
            let root = scratch("nested-backups");
            let mut s = fake_instance(&root, ServerRunner::Kilnctl);
            let dir = s.local_dir().unwrap().to_owned();
            let prefix = crate::util::with_suffix(&dir, ".pfx");
            let backups = if below_prefix { &prefix } else { &dir }.join("backups");
            s.prefix = Some(prefix.clone());
            s.backup_dir = Some(backups.clone());
            std::fs::create_dir_all(&backups).unwrap();
            let own = backups.join("local-savegame-20261226-010000Z.tar.gz");
            let other = backups.join("forgotten-savegame-20261226-010000Z.tar.gz");
            std::fs::write(&own, b"own").unwrap();
            std::fs::write(&other, b"other").unwrap();
            let result = delete_own_files(&s, &dir, &[]);
            assert!(dir.is_dir() && own.is_file() && other.is_file(), "nested backups removed in {}", backups.display());
            assert_eq!(result.unwrap_err().code, ErrorCode::Refused);
            std::fs::remove_file(other).unwrap();
            delete_own_files(&s, &dir, &[]).unwrap();
            assert!(!dir.exists() && !prefix.exists());
            std::fs::remove_dir_all(root).unwrap();
        }
    }

    #[test]
    fn review_nested_custom_prefix_stays() {
        let root = scratch("nested-prefix");
        let mut s = fake_instance(&root, ServerRunner::Kilnctl);
        let prefix = s.local_dir().unwrap().join("custom");
        std::fs::create_dir_all(&prefix).unwrap();
        s.prefix = Some(prefix.clone());
        let result = delete_own_files(&s, s.local_dir().unwrap(), &[]);
        assert!(prefix.is_dir());
        assert_eq!(result.unwrap_err().code, ErrorCode::Refused);
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn review_removal_keeps_subfolders_of_another_world() {
        let root = scratch("inside-world");
        let a = fake_instance(&root.join("world"), ServerRunner::Kilnctl);
        let mut b = fake_instance(&root.join("two"), ServerRunner::Kilnctl);
        b.id = "b".into();
        std::fs::write(b.local_dir().unwrap().join(super::super::game::CONFIG),
            serde_json::json!({"saveDirectory": root.join("world")}).to_string()).unwrap();
        let result = delete_own_files(&a, a.local_dir().unwrap(), &[b]);
        assert!(a.local_dir().unwrap().is_dir());
        assert_eq!(result.unwrap_err().code, ErrorCode::Refused);
        std::fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn review_shared_default_and_numeric_server_names() {
        let root = scratch("shared-default");
        let mut s = fake_instance(&root, ServerRunner::Kilnctl);
        s.id = "a".into();
        let shared = s.backups().unwrap();
        std::fs::create_dir_all(&shared).unwrap();
        let mut other = fake_instance(&root.join("other"), ServerRunner::Kilnctl);
        other.id = "a-savegame-2".into();
        other.backup_dir = Some(shared.clone());
        let foreign = "a-savegame-2-savegame-20261226-010000Z.tar.gz";
        let own = "a-savegame-20261226-010000Z.tar.gz";
        for name in [own, foreign, "a-savegame-1-notes.tar.gz"] {
            std::fs::write(shared.join(name), b"save").unwrap();
        }
        delete_own_files(&s, s.local_dir().unwrap(), &[other]).unwrap();
        assert!(shared.join(foreign).is_file());
        // The other server's record has since gone, but its backups remain.
        std::fs::create_dir_all(s.local_dir().unwrap()).unwrap();
        delete_own_files(&s, s.local_dir().unwrap(), &[]).unwrap();
        assert!(shared.join(foreign).is_file());
        assert!(shared.join("a-savegame-1-notes.tar.gz").is_file());
        assert!(!shared.join(own).exists());
        assert!(!own_backup("a", foreign));
        std::fs::remove_dir_all(root).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn review_steam_parent_link_is_protected() {
        let root = scratch("linked-steam");
        let s = fake_instance(&root.join("SteamApps"), ServerRunner::Windows);
        let alias = root.join("alias");
        std::os::unix::fs::symlink(root.join("SteamApps"), &alias).unwrap();
        assert!(delete_own_files(&s, &alias.join("server"), &[]).is_err());
        assert!(s.local_dir().unwrap().is_dir());
        std::fs::remove_dir_all(root).unwrap();
    }

    /// Deleting a server's files takes only what is its own: its folder; its default prefix and own backups; in a
    /// backup folder the instance names (one for several servers) only its own backups, never another server's (`a-b` is
    /// not `a`'s) or a file it does not know; and never anything in a Steam library, whichever slash or case the path has.
    #[test]
    fn deleting_a_servers_files_leaves_what_other_servers_share() {
        let root = scratch("delete-own");
        let shared = root.join("shared-backups");
        std::fs::create_dir_all(shared.join("a-before-mods-off/20261226-010000Z")).unwrap();
        std::fs::create_dir_all(shared.join("a-b-before-mods-off")).unwrap();
        std::fs::create_dir_all(shared.join("before-restore-20261226-010000Z")).unwrap();
        for f in ["a-savegame-20261226-010000Z.tar.gz", "a-savegame-20261226-010000Z-2.tar.gz", "a-b-savegame-20261226-010000Z.tar.gz", "notes.txt"] {
            std::fs::write(shared.join(f), b"x").unwrap();
        }
        let custom_prefix = root.join("wine");
        std::fs::create_dir_all(&custom_prefix).unwrap();
        let mut s = fake_instance(&root, ServerRunner::Kilnctl);
        s.id = "a".into();
        s.backup_dir = Some(shared.clone());
        s.prefix = Some(custom_prefix.clone());
        let dir = s.dir.clone().unwrap();
        super::delete_own_files(&s, &dir, &[]).unwrap();
        assert!(!dir.exists());
        let mut left: Vec<String> = std::fs::read_dir(&shared).unwrap().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect();
        left.sort();
        assert_eq!(left, ["a-b-before-mods-off", "a-b-savegame-20261226-010000Z.tar.gz", "before-restore-20261226-010000Z", "notes.txt"]);
        assert!(custom_prefix.is_dir(), "a prefix the instance names stays");

        // the defaults holding only this server’s own files go whole
        let mut s = fake_instance(&root.join("two"), ServerRunner::Kilnctl);
        let dir = s.dir.clone().unwrap();
        let (pfx, backups) = (crate::util::with_suffix(&dir, ".pfx"), crate::util::with_suffix(&dir, ".backups"));
        std::fs::create_dir_all(pfx.join("drive_c")).unwrap();
        std::fs::create_dir_all(backups.join("local-before-mods-off")).unwrap();
        s.prefix = Some(pfx.clone());
        super::delete_own_files(&s, &dir, &[]).unwrap();
        assert!(!dir.exists() && !pfx.exists() && !backups.exists());

        // a Steam library's folder, Windows' way of writing it included, is never deleted
        for p in [r"D:\SteamLibrary\steamapps\common\EnshroudedServer", "/home/u/.steam/steam/SteamApps/common/EnshroudedServer"] {
            assert!(super::in_steam_library(std::path::Path::new(p)), "{p}");
        }
        let s = fake_instance(&root.join("three"), ServerRunner::Windows);
        let steam_like = root.join("three").join("steamapps").join("common").join("x");
        std::fs::create_dir_all(&steam_like).unwrap();
        assert_eq!(super::delete_own_files(&s, &steam_like, &[]).unwrap_err().code, crate::ErrorCode::Refused);
        assert!(steam_like.is_dir());
        let _ = std::fs::remove_dir_all(&root);
    }

    /// A server may name another one's default backup folder or prefix: removing that other one keeps them, and a server
    /// whose folder holds something of another server is not deleted at all.
    #[test]
    fn deleting_a_servers_files_keeps_defaults_another_server_uses() {
        let root = scratch("delete-shared-default");
        let mut a = fake_instance(&root.join("one"), ServerRunner::Kilnctl);
        a.id = "a".into();
        let dir = a.dir.clone().unwrap();
        let (pfx, backups) = (crate::util::with_suffix(&dir, ".pfx"), crate::util::with_suffix(&dir, ".backups"));
        std::fs::create_dir_all(pfx.join("drive_c")).unwrap();
        std::fs::create_dir_all(&backups).unwrap();
        for f in ["a-savegame-20261226-010000Z.tar.gz", "b-savegame-20261226-010000Z.tar.gz"] {
            std::fs::write(backups.join(f), b"x").unwrap();
        }
        a.prefix = Some(pfx.clone());
        let mut b = fake_instance(&root.join("two"), ServerRunner::Kilnctl);
        b.id = "b".into();
        b.backup_dir = Some(backups.clone());
        b.prefix = Some(pfx.clone());

        // something of b lies in a's folder: refused, and nothing is gone
        let mut inside = b.clone();
        inside.backup_dir = Some(dir.join("logs"));
        let e = super::delete_own_files(&a, &dir, &[a.clone(), inside]).unwrap_err();
        assert_eq!(e.code, crate::ErrorCode::Refused);
        assert!(dir.join("logs").is_dir() && pfx.is_dir() && backups.join("a-savegame-20261226-010000Z.tar.gz").exists());

        super::delete_own_files(&a, &dir, &[a.clone(), b]).unwrap();
        assert!(!dir.exists() && pfx.join("drive_c").is_dir());
        let left: Vec<String> = std::fs::read_dir(&backups).unwrap().flatten().map(|e| e.file_name().to_string_lossy().into_owned()).collect();
        assert_eq!(left, ["b-savegame-20261226-010000Z.tar.gz"]);
        let _ = std::fs::remove_dir_all(&root);
    }
}
