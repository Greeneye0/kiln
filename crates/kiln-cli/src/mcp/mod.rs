// SPDX-License-Identifier: MIT
//! `kiln mcp`: the Kiln modding MCP server (docs/kiln/modding/mcp.md). stdio by default (every tool), `--http <addr>`
//! for the hosted kind (the knowledge tools only), `kiln mcp bundle` to make the data bundle from a checkout.
//!
//! stdout belongs to the protocol in stdio mode: everything this module says goes to stderr.

pub mod bundle;
pub mod explain;
pub mod handler;
pub mod http;
pub mod knowledge;
pub mod local;
pub mod text;
pub mod tools;
#[cfg(test)]
mod tests;

use crate::out::CliError;
use anyhow::{Context, Result};
use bundle::Bundle;
use handler::{Data, KilnMcp};
use std::path::{Path, PathBuf};

#[derive(clap::Args)]
pub struct McpArgs {
    #[command(subcommand)]
    pub cmd: Option<McpCmd>,
    /// Serve Streamable HTTP on this address (e.g. 127.0.0.1:8798) instead of stdio: the knowledge tools only.
    #[arg(long, value_name = "ADDR")]
    pub http: Option<String>,
    /// The data bundle (a kiln-mcp-data-<version>.zip or its folder); default: $KILN_MCP_DATA, the one next to kiln, the cache.
    #[arg(long, value_name = "PATH")]
    pub data: Option<PathBuf>,
    /// Never download a data bundle.
    #[arg(long)]
    pub offline: bool,
    /// HTTP: the endpoint's path.
    #[arg(long, default_value = "/mcp")]
    pub path: String,
    /// HTTP: a Host header value to accept (repeatable; default: the loopback names).
    #[arg(long = "allowed-host", value_name = "HOST")]
    pub allowed_host: Vec<String>,
    /// HTTP: count rate limits per X-Real-IP from a loopback peer (behind nginx).
    #[arg(long)]
    pub trust_proxy: bool,
    /// HTTP: requests per minute per address.
    #[arg(long, default_value_t = 120)]
    pub rate: u32,
    /// HTTP: the largest request body, in bytes.
    #[arg(long, default_value_t = 512 * 1024)]
    pub max_body: usize,
    /// HTTP: requests at once.
    #[arg(long, default_value_t = 32)]
    pub concurrent: usize,
}

#[derive(clap::Subcommand)]
pub enum McpCmd {
    /// Make the data bundle (kiln-mcp-data-<version>.zip) from a Kiln checkout.
    Bundle {
        /// The checkout (default: $KILN_REPO, else the one this kiln was built from).
        #[arg(long)]
        repo: Option<PathBuf>,
        /// The Kiln version it is for (default: this kiln's).
        #[arg(long)]
        version: Option<String>,
        /// The zip to write (default: ./kiln-mcp-data-<version>.zip).
        #[arg(long, short = 'o')]
        out: Option<PathBuf>,
        /// A frostdev.io checkout for the wiki pages and known issues (default: $KILN_SITE_DIR when set).
        #[arg(long)]
        site: Option<PathBuf>,
    },
    /// Say which data bundle `kiln mcp` would use, without downloading one.
    Which,
    /// Run one knowledge tool on the bundle and print its text (scripts and checks; no protocol).
    #[command(hide = true)]
    Call {
        tool: String,
        /// The arguments as a JSON object.
        #[arg(default_value = "{}")]
        args: String,
    },
}

pub fn run(a: McpArgs, json: bool) -> Result<i32> {
    match a.cmd {
        Some(McpCmd::Bundle { repo, version, out, site }) => return make_bundle(repo, version, out, site, json),
        Some(McpCmd::Which) => {
            let (p, why) = find_local(a.data.as_deref()).ok_or_else(|| CliError::new("not_found", "no data bundle here: `kiln mcp` would download one (or pass --data)"))?;
            if json {
                crate::out::print_json(&serde_json::json!({"ok": true, "data": p, "from": why}));
            } else {
                println!("{} ({why})", p.display());
            }
            return Ok(0);
        }
        Some(McpCmd::Call { tool, args }) => {
            let v: serde_json::Value = serde_json::from_str(&args).map_err(|e| CliError::usage(format!("args: {e}")))?;
            let (p, _) = find_local(a.data.as_deref()).ok_or_else(|| CliError::usage("pass --data <bundle>"))?;
            let b = Bundle::load(&p)?;
            return Ok(match handler::knowledge_call(&b, &tool, &v) {
                Ok(t) => {
                    println!("{t}");
                    0
                }
                Err(t) => {
                    println!("{t}");
                    1
                }
            });
        }
        None => {}
    }
    let rt = tokio::runtime::Builder::new_multi_thread().worker_threads(4).enable_all().build()?;
    match a.http.clone() {
        Some(addr) => {
            // never a download and never a checkout: the hosted kind reads the bundle it is given, and only that
            let data = a.data.clone().or_else(|| std::env::var_os("KILN_MCP_DATA").filter(|v| !v.is_empty()).map(PathBuf::from))
                .ok_or_else(|| CliError::usage("--http needs --data <bundle zip or folder> (or $KILN_MCP_DATA)"))?;
            let b = Bundle::load(&data).with_context(|| format!("loading the data bundle {}", data.display()))?;
            let opts = http::HttpOpts {
                addr: addr.parse().map_err(|_| CliError::usage(format!("--http {addr}: an address like 127.0.0.1:8798")))?,
                path: if a.path.starts_with('/') { a.path.clone() } else { format!("/{}", a.path) },
                allowed_hosts: a.allowed_host.clone(),
                trust_proxy: a.trust_proxy,
                rate: a.rate,
                max_body: a.max_body,
                concurrent: a.concurrent,
                data_path: Some(data),
            };
            rt.block_on(async move {
                let ct = tokio_util::sync::CancellationToken::new();
                let stop = ct.clone();
                tokio::spawn(async move {
                    shutdown_signal().await;
                    eprintln!("kiln mcp: stopping");
                    stop.cancel();
                });
                http::serve(Data::new(b), opts, ct, None).await
            })?;
            Ok(0)
        }
        None => {
            let b = local_bundle(a.data.as_deref(), a.offline)?;
            eprintln!("kiln mcp: stdio, data: Kiln {} (mod API {})", b.meta.kiln, b.meta.mod_api);
            rt.block_on(async move {
                use rmcp::ServiceExt;
                let server = KilnMcp { data: Data::new(b), local: true, stats: None };
                let running = server.serve(rmcp::transport::stdio()).await.map_err(|e| anyhow::anyhow!("mcp: {e}"))?;
                running.waiting().await.map_err(|e| anyhow::anyhow!("mcp: {e}"))?;
                anyhow::Ok(())
            })?;
            // stdin's blocking read may still hold a runtime thread: do not wait for it
            rt.shutdown_background();
            Ok(0)
        }
    }
}

async fn shutdown_signal() {
    #[cfg(unix)]
    {
        use tokio::signal::unix::{SignalKind, signal};
        if let Ok(mut term) = signal(SignalKind::terminate()) {
            tokio::select! {
                _ = tokio::signal::ctrl_c() => {}
                _ = term.recv() => {}
            }
            return;
        }
    }
    let _ = tokio::signal::ctrl_c().await;
}

fn bundle_name(v: &str) -> String {
    format!("kiln-mcp-data-{v}.zip")
}

/// A release name as a bundle names its Kiln (`0.2.0-dev.33.36`): letters, digits, `.`, `-` and `+`, not starting with `.`.
fn release_name_ok(v: &str) -> bool {
    !v.is_empty() && v.len() <= 64 && !v.starts_with('.') && v.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'-' | b'+'))
}

fn cache_dir() -> Option<PathBuf> {
    kiln_manage::paths::DataDirs::locate().ok().map(|d| d.root.join("cache").join("mcp"))
}

/// The newest `kiln-mcp-data-*.zip` in a folder (this Kiln's own first).
fn in_folder(dir: &Path) -> Option<PathBuf> {
    let own = dir.join(bundle_name(kiln_manage::version()));
    if own.is_file() {
        return Some(own);
    }
    let mut best: Option<(kiln_manage::semver::SemVersion, PathBuf)> = None;
    for e in std::fs::read_dir(dir).ok()?.flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        let Some(v) = name.strip_prefix("kiln-mcp-data-").and_then(|r| r.strip_suffix(".zip")) else { continue };
        let Some(sv) = kiln_manage::semver::SemVersion::try_parse(v) else { continue };
        if best.as_ref().is_none_or(|(b, _)| sv.compare(b) == std::cmp::Ordering::Greater) {
            best = Some((sv, e.path()));
        }
    }
    best.map(|(_, p)| p)
}

/// Where a bundle is without downloading: --data, $KILN_MCP_DATA, next to kiln, the cache.
pub fn find_local(data: Option<&Path>) -> Option<(PathBuf, &'static str)> {
    if let Some(d) = data {
        return Some((d.to_path_buf(), "--data"));
    }
    if let Some(e) = std::env::var_os("KILN_MCP_DATA").filter(|v| !v.is_empty()) {
        return Some((PathBuf::from(e), "KILN_MCP_DATA"));
    }
    if let Some(dir) = std::env::current_exe().ok().and_then(|e| e.parent().map(Path::to_path_buf))
        && let Some(p) = in_folder(&dir)
    {
        return Some((p, "next to kiln"));
    }
    if let Some(dir) = cache_dir()
        && let Some(p) = in_folder(&dir)
    {
        return Some((p, "the cache"));
    }
    None
}

/// The bundle the local server uses: one found here, a checkout's (a development kiln), else one download into the
/// cache (never with `--offline`).
fn local_bundle(data: Option<&Path>, offline: bool) -> Result<Bundle> {
    if let Some((p, why)) = find_local(data) {
        return Bundle::load(&p).with_context(|| format!("loading the data bundle {} ({why})", p.display()));
    }
    if let Some(repo) = crate::tools::repo().filter(|r| r.join("agent/skills/kiln-modding/SKILL.md").is_file()) {
        eprintln!("kiln mcp: no data bundle; reading the checkout {}", repo.display());
        let site = std::env::var_os("KILN_SITE_DIR").map(PathBuf::from);
        let files = bundle::collect(&bundle::BuildInput { repo: &repo, site: site.as_deref(), version: kiln_manage::version() })?;
        return Bundle::from_files(&files);
    }
    if offline {
        return Err(CliError::new("not_found", "no data bundle here and --offline: pass --data <kiln-mcp-data zip>, or run once without --offline to download it").into());
    }
    let p = download()?;
    Bundle::load(&p).with_context(|| format!("loading the downloaded data bundle {}", p.display()))
}

/// Downloads this Kiln's bundle (else the hosted server's current one) into the cache, once.
fn download() -> Result<PathBuf> {
    let dir = cache_dir().ok_or_else(|| CliError::new("not_found", "no Kiln data folder to cache the data bundle in: pass --data"))?;
    let v = kiln_manage::version();
    let urls = [format!("https://frostdev.io/kiln/downloads/{v}/sdk/{}", bundle_name(v)), "https://frostdev.io/kiln/mcp/data.zip".to_string()];
    download_into(&dir, &kiln_manage::net::UreqTransport::new(), &urls)
}

/// An interrupted download can leave its own partial zip or the older, shared one.
fn clear_old_downloads(dir: &Path) {
    let Ok(entries) = std::fs::read_dir(dir) else { return };
    for e in entries.flatten() {
        let name = e.file_name();
        let Some(name) = name.to_str() else { continue };
        let pid = name.strip_prefix(".download-").and_then(|s| s.strip_suffix(".part"));
        if name != ".download.part" && !pid.is_some_and(|s| !s.is_empty() && s.bytes().all(|b| b.is_ascii_digit())) {
            continue;
        }
        if let Ok(m) = e.metadata() && m.is_file() && let Ok(t) = m.modified()
            && t.elapsed().is_ok_and(|age| age.as_secs() > 24 * 60 * 60)
        {
            let _ = std::fs::remove_file(e.path());
        }
    }
}

/// The first of `urls` that gives a bundle, into `dir` as `kiln-mcp-data-<its Kiln>.zip`.
fn download_into(dir: &Path, t: &dyn kiln_manage::net::Transport, urls: &[String]) -> Result<PathBuf> {
    use kiln_manage::net::{Client, Policy, Request};
    std::fs::create_dir_all(dir)?;
    clear_old_downloads(dir);
    let client = Client::new(Policy::new("frostdev.io").plain_host("frostdev.io"), t, &format!("kiln-mcp/{}", kiln_manage::version()));
    let mut last = String::new();
    for url in urls {
        eprintln!("kiln mcp: downloading the data bundle from {url}");
        // a partial file of this process's own: two kiln mcp started at once with no bundle yet share the cache
        let tmp = dir.join(format!(".download-{}.part", std::process::id()));
        let mut f = std::fs::File::create(&tmp)?;
        match client.download(Request::get(url).max_response(bundle::MAX_ZIP), &mut f) {
            Ok(r) if r.status == 200 => {
                drop(f);
                let loaded = std::fs::read(&tmp).map_err(anyhow::Error::from).and_then(|bytes| Bundle::from_files(&bundle::read_zip(&bytes)?));
                let b = match loaded {
                    Ok(b) => b,
                    Err(e) => {
                        let _ = std::fs::remove_file(&tmp);
                        return Err(e);
                    }
                };
                // the Kiln it names becomes its file name in the cache: a release name, never a path
                if release_name_ok(&b.meta.kiln) {
                    let to = dir.join(bundle_name(&b.meta.kiln));
                    std::fs::rename(&tmp, &to)?;
                    return Ok(to);
                }
                last = format!("{url}: the bundle names Kiln {:?}, which is no release name", b.meta.kiln);
            }
            Ok(r) => last = format!("{url}: HTTP {}", r.status),
            Err(e) => last = format!("{url}: {}", e.message),
        }
        let _ = std::fs::remove_file(&tmp);
    }
    Err(CliError::new("not_found", format!("no data bundle could be downloaded ({last}): pass --data <kiln-mcp-data zip>")).into())
}

fn make_bundle(repo: Option<PathBuf>, version: Option<String>, out: Option<PathBuf>, site: Option<PathBuf>, json: bool) -> Result<i32> {
    let repo = repo.or_else(crate::tools::repo).ok_or_else(|| CliError::usage("which checkout? --repo <Kiln checkout> (or $KILN_REPO)"))?;
    let version = version.unwrap_or_else(|| kiln_manage::version().to_string());
    let site = site.or_else(|| std::env::var_os("KILN_SITE_DIR").filter(|v| !v.is_empty()).map(PathBuf::from));
    let out = out.unwrap_or_else(|| PathBuf::from(bundle_name(&version)));
    let files = bundle::collect(&bundle::BuildInput { repo: &repo, site: site.as_deref(), version: &version })?;
    // the bundle must load: a parse problem is found here, not on the hosted server
    let b = Bundle::from_files(&files).context("the new bundle does not load")?;
    let size = bundle::write_zip(&files, &out)?;
    let summary = serde_json::json!({"ok": true, "out": out, "bytes": size, "files": files.len(), "kiln": b.meta.kiln, "modApi": b.meta.mod_api,
        "types": b.types.len(), "pages": b.docs.len(), "capabilities": b.caps.len(), "releases": b.released.len(), "wiki": files.keys().any(|k| k.starts_with("wiki/"))});
    if json {
        crate::out::print_json(&summary);
    } else {
        println!("{}: {} files, {} bytes (Kiln {}, mod API {}; {} types, {} pages, {} capability rows)", out.display(), files.len(), size, b.meta.kiln, b.meta.mod_api, b.types.len(), b.docs.len(), b.caps.len());
    }
    Ok(0)
}
