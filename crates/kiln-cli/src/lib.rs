// SPDX-License-Identifier: MIT
//! `kiln`: the modder's command line for Kiln (docs/kiln/modding/cli.md). Every command that returns data takes
//! `--json` (one JSON document on stdout; errors as `{"ok":false,"error":{"code","message"}}`); exit codes: 0 ok,
//! 1 failure, 2 usage.
//!
//! It drives what already exists instead of re-implementing it: `dotnet new` (Kiln.Templates), `dotnet build` with
//! Kiln.Sdk's targets (KilnDeploy, KilnPack), CMake + `kiln_plugin` for native mods, the cook tools in the Kiln
//! repository (tools/modelcook, tools/impact, tools/soundcook), the control folder (`reload`, `test`), kiln.log
//! (kiln_manage::logs), Kiln.Testing's result files, the launcher's server instances and the dev labs, the linter
//! (kiln_manage::lint), the game-data catalogs (kiln_manage::catalog) and netcoredbg (`debug`).

mod build;
mod control;
mod debug;
mod debug_inspect;
mod blocks;
mod logs;
mod mcp;
mod new;
mod out;
mod project;
mod publish;
mod server;
mod tools;
mod skeleton;
mod vfx;
mod boot_snapshot;
mod updates;
mod libraries;

#[cfg(feature = "catalog")]
mod catalog;
#[cfg(feature = "lint")]
mod lint;

use clap::{Parser, Subcommand};
use std::path::PathBuf;

#[derive(Parser)]
#[command(name = "kiln", version = kiln_manage::version(), about = "Kiln mod development: new, build, cook, run, deploy, reload, test, debug, lint, pack, logs, catalog, mcp",
          after_help = "Server resolution: --server (a folder, a lab name or a server instance id), else $KILN_SERVER, else the project's KilnServer property.\nDocs: docs/kiln/modding/cli.md")]
struct Cli {
    /// Machine-readable output: one JSON document on stdout.
    #[arg(long, global = true)]
    json: bool,
    #[command(subcommand)]
    cmd: Cmd,
}

#[derive(Subcommand)]
enum Cmd {
    /// Create a mod from a template (dotnet new kiln-<kind>); --list shows them.
    New(new::NewArgs),
    /// Build a mod project (dotnet build, or CMake for native mods); runs `kiln cook` first when a recipe is out of date.
    Build(build::BuildArgs),
    /// Make the game-derived files of a mod from the installed game (cook.json recipes: models, Impact, sounds).
    Cook(build::CookArgs),
    /// Copy the built mod into a server's (or game's) kiln/mods (native: kiln/native); --reload hot-reloads it.
    Deploy(build::DeployArgs),
    /// Package the mod: <id>-<version>.kiln and a Nexus release .zip (native mods: folder zip).
    Pack(build::PackArgs),
    /// Inspect community contracts, preview compatibility or select locked local packages offline.
    Library(libraries::Args),
    /// Release a packed mod at GitHub: a plan to review first (sends nothing), then --apply, --publish-draft.
    Publish(publish::PublishArgs),
    /// Start (or stop, restart, check) a local server: a dev lab or a launcher/kilnctl server instance.
    Run(server::RunArgs),
    /// Hot-reload a mod in the running server (control folder `reload <id>`).
    Reload(control::ReloadArgs),
    /// Re-read Installed Mods details from the manifests on disk without reloading any code.
    RefreshMetadata(control::RefreshMetadataArgs),
    /// Run a mod's [KilnTest] methods in the running server and print the report.
    Test(control::TestArgs),
    /// Attach a debugger to the mods of a running local server or game client (--dap: a debug adapter for editors; never ends the game).
    Debug(debug::DebugArgs),
    /// The Windows side of `kiln debug` (helper protocol on stdin/stdout; run by kiln debug under a target's runner).
    #[command(hide = true)]
    DebugInspect(debug_inspect::InspectArgs),
    /// Show or follow kiln/logs/kiln.log (filter by mod or level).
    Logs(logs::LogsArgs),
    /// Lint mod files (manifests, data packs, recipes) with the Kiln linter.
    Lint(LintArgs),
    /// What a server's mods' building blocks became: items, templates, programs, and what went wrong.
    Blocks(blocks::BlocksArgs),
    /// The local game-data catalog (items, templates, perks, ...) made from your installed game.
    Catalog(CatalogArgs),
    /// One game VFX from the catalog: what finds it, how long it runs, what it takes.
    Vfx(vfx::VfxArgs),
    /// The player's skeleton, or a glider's in flight, from your installed game, as a glTF to weight a model of your own against, with a body to model around.
    Skeleton(skeleton::SkeletonArgs),
    /// Make the game-data snapshot Mod.OnBoot reads (items, templates, skill nodes, materials) for a game folder.
    BootSnapshot(boot_snapshot::BootSnapshotArgs),
    /// Look for newer versions of the installed mods: a notice and a link per mod, never a download.
    Updates(updates::UpdatesArgs),
    /// The Kiln modding MCP server for AI agents: stdio (every tool) or --http (the knowledge tools); `bundle` makes its data.
    Mcp(mcp::McpArgs),
}

#[derive(clap::Args)]
pub struct LintArgs {
    /// Files, mod folders or a profile folder (default: the current folder).
    pub paths: Vec<PathBuf>,
    /// The game-data catalog to check references against (default: kiln catalog's).
    #[arg(long)]
    pub catalog: Option<PathBuf>,
    /// Lint across the mods of this profile folder.
    #[arg(long)]
    pub profile: Option<PathBuf>,
    /// error | warning | info | hint
    #[arg(long, value_name = "LEVEL")]
    pub min_severity: Option<String>,
    /// Turn a rule off (repeatable), e.g. --off KL203.
    #[arg(long = "off", value_name = "RULE")]
    pub off: Vec<String>,
    /// List the linter's rules (code, name, severity, title).
    #[arg(long)]
    pub list_rules: bool,
    /// Read the file text from stdin (an unsaved editor buffer); --stdin-path names it.
    #[arg(long)]
    pub stdin: bool,
    #[arg(long, value_name = "PATH")]
    pub stdin_path: Option<PathBuf>,
}

#[derive(clap::Args)]
pub struct CatalogArgs {
    #[command(subcommand)]
    pub cmd: CatalogCmd,
}

#[derive(Subcommand)]
pub enum CatalogCmd {
    /// Where the catalogs are and whether they match the installed game.
    Status {
        /// The game (client or server) folder to compare with (default: detected).
        #[arg(long)]
        game: Option<PathBuf>,
    },
    /// Make or refresh the catalogs from the installed game (only when outdated, unless --force).
    Build {
        /// client | server (default: every side found)
        #[arg(long)]
        side: Option<String>,
        /// The game folder (default: detected through Steam).
        #[arg(long)]
        game: Option<PathBuf>,
        #[arg(long)]
        force: bool,
        /// Also write the reflection dump for locally generated Kiln.Game types (<catalog>/types/, docs/kiln/modding/catalogs.md).
        #[arg(long)]
        types: bool,
    },
    /// Print the catalog folder and files.
    Path,
    /// Find entries by name, display name, id or GUID.
    Search {
        query: String,
        /// items | templates | perks | buffs | skills | sequences | ...
        #[arg(long)]
        section: Option<String>,
        #[arg(long, default_value_t = 20)]
        limit: usize,
        /// client | server
        #[arg(long)]
        side: Option<String>,
    },
}

/// The command line. `version`: Kiln's, `kiln_stamp::version!()` of the program (main.rs); `sdk_version`: the MDK packages
/// this kiln came with (tools.rs), a release's.
pub fn main(version: &'static str, sdk_version: Option<&'static str>) {
    kiln_manage::buildinfo::set(version);
    tools::set_sdk_version(sdk_version);
    let raw_args: Vec<std::ffi::OsString> = std::env::args_os().collect();
    if kiln_manage::cookclips::is_cli_arg_os(&raw_args) {
        std::process::exit(kiln_manage::cookclips::run_stdio());
    }
    if kiln_manage::cookmodels::is_cli_arg_os(&raw_args) {
        std::process::exit(kiln_manage::cookmodels::run_stdio());
    }
    if kiln_manage::cooksounds::is_cli_arg_os(&raw_args) {
        std::process::exit(kiln_manage::cooksounds::run_stdio());
    }
    if let Ok(exe) = std::env::current_exe() {
        kiln_manage::cookclips::set_helper(exe);
    }
    let cli = Cli::parse();
    let json = cli.json;
    // kiln mcp holds no lock on the data folder for its whole session (hours): each command it runs takes its own
    if let Cmd::Mcp(a) = cli.cmd {
        std::process::exit(match mcp::run(a, json) {
            Ok(code) => code,
            Err(e) => out::fail_to_stderr(&e, json),
        });
    }
    // Keep the root in use stable for the whole command, including SDK extraction and child tools. Commands that
    // do not use an existing data root need not create one; their own locating errors remain unchanged.
    let lock = (|| -> anyhow::Result<_> {
        let Ok(dirs) = kiln_manage::paths::DataDirs::locate() else { return Ok(None) };
        if !dirs.root.is_dir() { return Ok(None) }
        kiln_manage::data_folder::DataLock::shared(&dirs.root)?
            .map(Some)
            .ok_or_else(|| out::CliError::new("busy", "Kiln is moving or recovering its data folder: wait for it to finish.").into())
    })();
    let r = lock.and_then(|_lock| match cli.cmd {
        Cmd::New(a) => new::run(a, json),
        Cmd::Build(a) => build::build(a, json),
        Cmd::Cook(a) => build::cook(a, json),
        Cmd::Deploy(a) => build::deploy(a, json),
        Cmd::Pack(a) => build::pack(a, json),
        Cmd::Library(a) => libraries::run(a, json),
        Cmd::Publish(a) => publish::run(a, json),
        Cmd::Run(a) => server::run(a, json),
        Cmd::Reload(a) => control::reload(a, json),
        Cmd::RefreshMetadata(a) => control::refresh_metadata(a, json),
        Cmd::Test(a) => control::test(a, json),
        Cmd::Debug(a) => debug::run(a, json),
        Cmd::DebugInspect(a) => debug_inspect::run(a, json),
        Cmd::Logs(a) => logs::run(a, json),
        Cmd::Lint(a) => lint_cmd(a, json),
        Cmd::Blocks(a) => blocks::run(a, json),
        Cmd::Catalog(a) => catalog_cmd(a, json),
        Cmd::Vfx(a) => vfx::run(a, json),
        Cmd::Skeleton(a) => skeleton::run(a, json),
        Cmd::BootSnapshot(a) => boot_snapshot::run(a, json),
        Cmd::Updates(a) => updates::run(a, json),
        Cmd::Mcp(_) => unreachable!("handled above"),
    });
    std::process::exit(match r {
        Ok(code) => code,
        Err(e) => out::fail(&e, json),
    });
}

#[cfg(feature = "lint")]
fn lint_cmd(a: LintArgs, json: bool) -> anyhow::Result<i32> {
    lint::run(a, json)
}
#[cfg(not(feature = "lint"))]
fn lint_cmd(_: LintArgs, _: bool) -> anyhow::Result<i32> {
    Err(out::CliError::new("unavailable", "this kiln was built without the linter (cargo feature `lint`)").into())
}

#[cfg(feature = "catalog")]
fn catalog_cmd(a: CatalogArgs, json: bool) -> anyhow::Result<i32> {
    catalog::run(a, json)
}
#[cfg(not(feature = "catalog"))]
fn catalog_cmd(_: CatalogArgs, _: bool) -> anyhow::Result<i32> {
    Err(out::CliError::new("unavailable", "this kiln was built without catalogs (cargo feature `catalog`)").into())
}
