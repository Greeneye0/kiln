// SPDX-License-Identifier: MIT
//! kilnctl: installs, deploys Kiln into and runs Enshrouded dedicated servers under Wine on Linux, without the Steam
//! client. One instance file per server: ~/.config/kiln/instances/<name>.toml. See docs/kiln/kilnctl.md.
mod buildpacks;
mod bundle;
mod capsweep;
mod client;
mod config;
mod console;
#[cfg(unix)]
mod control;
#[cfg(feature = "cook")]
mod cook;
mod gate;
mod gate_report;
mod kiln;
mod lock;
mod ops;
mod pack;
mod preflight;
mod profiles;
mod procs;
mod regproof;
mod registry;
mod report;
mod run;
mod server;
mod sigport;
mod steam;
mod supervise;
mod tick_compare;
mod util;
mod wine;

use clap::{Args, Parser, Subcommand};
use std::path::PathBuf;
use std::process::ExitCode;
use std::time::Duration;

#[derive(Parser)]
#[command(name = "kilnctl", version = kiln_manage::version(), about = "Run Enshrouded dedicated servers with Kiln under Wine (SteamCMD, no Steam client)")]
struct Cli {
    /// Confirm that Enshrouded and local servers are closed if Kiln cannot check. Never ignores a running game.
    #[arg(long, global = true)]
    game_closed: bool,
    #[command(subcommand)]
    cmd: Cmd,
}

/// The lab gate (a copy of the instance with policy any and Kiln's self tests; docs/kiln/sigport.md)
#[derive(Args, Clone)]
struct GateArgs {
    /// Test mods (mods/tests/<id>), comma separated [default: world, players, chat, items, settings, gameplay,
    /// hooks, combat, spawn, content, registry-proof (the registry proof's lab evidence)]
    #[arg(long, value_delimiter = ',')]
    tests: Option<Vec<String>>,
    /// UDP query port of the copy [default: the instance's + 1]
    #[arg(long)]
    gate_port: Option<u16>,
    /// Seconds to wait for the copy's world
    #[arg(long, default_value_t = 300)]
    gate_boot_timeout: u64,
    /// Seconds to wait for the tests' summaries after the world is up
    #[arg(long, default_value_t = 300)]
    gate_test_timeout: u64,
    /// Also run the instance's own mods and native plugins in the copy (off: a mod may reach outside the folder)
    #[arg(long)]
    gate_instance_mods: bool,
}

impl GateArgs {
    fn opts(&self) -> gate::GateOpts {
        gate::GateOpts {
            tests: self.tests.clone().unwrap_or_else(|| gate::DEFAULT_TESTS.iter().map(|s| s.to_string()).collect()),
            port: self.gate_port,
            boot_timeout: Duration::from_secs(self.gate_boot_timeout),
            test_timeout: Duration::from_secs(self.gate_test_timeout),
            exe: None,
            sigdb_tree: None,
            record: None,
            instance_mods: self.gate_instance_mods,
        }
    }
}

#[derive(Subcommand)]
enum Cmd {
    /// The Kiln control port (docs/kiln/launcher/control-port.md): serve, enable, disable, password, users, tokens, status
    #[cfg(unix)]
    Control {
        #[command(subcommand)]
        cmd: control::ControlCmd,
    },
    /// Write the instance file ~/.config/kiln/instances/<NAME>.toml
    Init {
        name: String,
        /// Server folder (created by install)
        #[arg(long)]
        dir: PathBuf,
        /// UDP query port
        #[arg(long, default_value_t = config::DEFAULT_PORT)]
        port: u16,
        /// ge (newest GE-Proton, pinned in the file), ge:<GE-Proton folder>, system, or a wine path
        #[arg(long, default_value = "ge")]
        wine: String,
        /// Wine prefix [default: <dir>.pfx]
        #[arg(long)]
        prefix: Option<PathBuf>,
        /// Savegame backups [default: <dir>.backups]
        #[arg(long)]
        backup_dir: Option<PathBuf>,
        /// Kiln policy written to kiln/kiln.json on deploy
        #[arg(long, value_enum, default_value = "ask")]
        policy: config::PolicyArg,
        /// Deploy the sample mod and native plugin too
        #[arg(long)]
        samples: bool,
        /// Kiln source tree [default: the tree kilnctl was built from]
        #[arg(long)]
        kiln_source: Option<PathBuf>,
        /// Kiln build output (KILN_OUT) [default: <kiln-source>/native/build]
        #[arg(long)]
        kiln_build: Option<PathBuf>,
        /// Overwrite an existing instance file
        #[arg(long)]
        force: bool,
    },
    /// Install or validate the server with SteamCMD (app 2278520, Windows depot)
    Install {
        name: String,
        /// Reflink-copy (cp --reflink) the game files of an existing install first; SteamCMD then only validates
        #[arg(long, value_name = "DIR")]
        reflink_from: Option<PathBuf>,
    },
    /// Create or update the Wine prefix (wineboot -i, null graphics driver) and verify it
    Prefix { name: String },
    /// Lay Kiln out in the server folder (tools/deploy-server.sh)
    Deploy {
        name: String,
        /// Kiln build output to deploy [default: kiln.build of the instance]
        #[arg(long, value_name = "KILN_OUT")]
        from: Option<PathBuf>,
        /// Also deploy the sample mod and native plugin
        #[arg(long)]
        samples: bool,
        /// Let deploy-server.sh build Kiln first (default: deploy the existing build)
        #[arg(long)]
        build: bool,
        /// Install this runtime bundle instead of running deploy-server.sh: its zip (kiln-runtime-*.zip) or the folder it
        /// was unpacked to (kiln-runtime.json at its root)
        #[arg(long, value_name = "BUNDLE", conflicts_with_all = ["from", "build"])]
        bundle: Option<PathBuf>,
    },
    /// Check that the instance can start (exit 1 on failure)
    Preflight { name: String },
    /// Run the server in the foreground (systemd's ExecStart); SIGINT/SIGTERM stop it with a save
    Run { name: String },
    /// Start the server in the background and wait for the world to run
    Start {
        name: String,
        /// Start the systemd user unit kiln@<NAME> instead of a detached runner
        #[arg(long)]
        systemd: bool,
        /// Seconds to wait for the world
        #[arg(long, default_value_t = 300)]
        timeout: u64,
    },
    /// Stop the server: SIGINT, wait for the save, wineserver -w
    Stop {
        name: String,
        /// Seconds to wait for the save [default: stop_timeout of the instance]
        #[arg(long)]
        timeout: Option<u64>,
    },
    /// Show the instance's state (exit 0 running, 3 stopped)
    Status { name: String },
    /// Data-only build packs (docs/kiln/build-packs.md): read Kiln's index on frostdev.io, remove the packs Kiln
    /// withdrew, and install the pack for the server's exe when its Kiln has no verified record of it (start does too)
    BuildPacks { name: String },
    /// Print the game log (or Kiln's log, or the detached runner's output)
    Logs {
        name: String,
        #[arg(short = 'n', long, default_value_t = 40)]
        lines: usize,
        #[arg(short, long)]
        follow: bool,
        /// kiln/logs/kiln.log
        #[arg(long, conflicts_with = "run")]
        kiln: bool,
        /// Output of kilnctl run started by kilnctl start
        #[arg(long)]
        run: bool,
    },
    /// Stop, back up the save, update with SteamCMD, check Kiln's symbols on the new build; on a build without a
    /// verified record port the symbols (sigport), boot the lab gate and mark the build verified on green; start again
    Update {
        name: String,
        /// Leave the server stopped afterwards
        #[arg(long)]
        no_start: bool,
        /// Seconds to wait for the world when starting again
        #[arg(long, default_value_t = 300)]
        timeout: u64,
        /// No stop, backup, SteamCMD or start: port + gate as if --new-exe had just been installed; writes no record
        #[arg(long)]
        dry_run: bool,
        /// With --dry-run: the exe to treat as the update [default: the instance's exe]
        #[arg(long, requires = "dry_run")]
        new_exe: Option<PathBuf>,
        /// The exe the definitions resolve on [default: the cached exe of the build before the update]
        #[arg(long)]
        old: Option<PathBuf>,
        /// Only report (the pre-sigport behaviour)
        #[arg(long)]
        no_port: bool,
        /// Port but do not boot the lab gate (then nothing is marked)
        #[arg(long)]
        no_gate: bool,
        /// Never write a verified record (leave it to a human)
        #[arg(long)]
        no_mark: bool,
        #[command(flatten)]
        gate: GateArgs,
    },
    /// Port Kiln's symbols to the instance's exe (tools/sigport/port.py), boot the lab gate; --mark writes the verified
    /// record on green
    Port {
        name: String,
        /// The exe the definitions resolve on [default: the newest cached exe with a verified record]
        #[arg(long)]
        old: Option<PathBuf>,
        /// The exe to port to [default: the instance's exe]
        #[arg(long)]
        new: Option<PathBuf>,
        /// Definitions (<tree>/server.json) [default: the deployed kiln/sigdb/server.json]
        #[arg(long)]
        defs: Option<PathBuf>,
        /// Do not boot the lab gate
        #[arg(long)]
        no_gate: bool,
        /// Write kiln/sigdb/builds/server/<sha256>.json with "verified": true when everything is green
        #[arg(long)]
        mark: bool,
        #[command(flatten)]
        gate: GateArgs,
    },
    /// The Gate's Conflicts (0.2.0-dev.32): status, conflicts, show <ref>, holds, from registry.json and, for one key's
    /// journal, the running server. `kilnctl gate <name>` (or `gate lab <name>`): boot the lab gate on the instance as it
    /// is (policy any + the self tests); --baseline records the result as the instance's baseline (verified builds only)
    #[command(args_conflicts_with_subcommands = true, subcommand_negates_reqs = true)]
    Gate {
        #[command(subcommand)]
        cmd: Option<GateCmd>,
        /// Instance whose lab gate to boot
        name: Option<String>,
        #[arg(long)]
        baseline: bool,
        #[command(flatten)]
        gate: GateArgs,
    },
    /// The registry proof of a game build (reflection diff, formulas, the lab's round trip, values diff, aliases): writes
    /// the regmap record (verified only when every step is green) and, with --mark, puts it into the instance
    Regproof {
        /// Instance name: its Kiln tree, exe, Kiln data folder and gate copy [default: none; then --tree]
        name: Option<String>,
        /// server | client
        #[arg(long, default_value = "server")]
        side: String,
        /// The Kiln tree (regmap/, schema/, tools/) [default: the instance's kiln.source]
        #[arg(long)]
        tree: Option<PathBuf>,
        /// The new build's exe, read as data and never run [default: the instance's]
        #[arg(long)]
        new_exe: Option<PathBuf>,
        /// The build the regmap was last proven on [default: the newest cached exe whose build has a verified regmap
        /// record, in the instance's kiln/regmap or the tree]
        #[arg(long)]
        old_exe: Option<PathBuf>,
        /// The new build's reflection dump (kfc.py types --closure ... --json-out) instead of its exe
        #[arg(long)]
        new_refl: Option<PathBuf>,
        /// The old build's reflection dump instead of its exe
        #[arg(long)]
        old_refl: Option<PathBuf>,
        /// The candidate record (regmap_check.py --record) instead of running it
        #[arg(long)]
        record: Option<PathBuf>,
        /// Carry exact layouts from this proven record; without --evidence or --mirror all writes stay held for a lab
        #[arg(long, conflicts_with_all = ["name", "mark", "first_build", "accept"], requires_all = ["tree", "out"])]
        carry_from: Option<PathBuf>,
        /// The new build's id table (regmap_check.py --ids-out)
        #[arg(long)]
        ids: Option<PathBuf>,
        /// The previous build's id table [default: the lab's data folder, else the maintainer folder ($KILN_REGMAP_IDS)]
        #[arg(long)]
        prev_ids: Option<PathBuf>,
        /// Lab outputs: files, or folders such as a Kiln data folder (round-trip suites, values exports, kiln.content's
        /// id tables; repeatable) [default with an instance: its kiln/data and its gate copy's]
        #[arg(long)]
        evidence: Vec<PathBuf>,
        /// The game's data build [default: the .kfc beside the new exe]
        #[arg(long)]
        game_build: Option<String>,
        /// Steam's build id [default: the instance's app manifest]
        #[arg(long)]
        steam_build: Option<String>,
        /// Output folder, outside the repository [default: <state>/regproof/<name>/<sha12>-<time>]
        #[arg(long)]
        out: Option<PathBuf>,
        /// No earlier build to compare with (waives the old reflection, values and id table)
        #[arg(long)]
        first_build: bool,
        /// A row whose reflection change a human reviewed (`items.speed`; repeatable)
        #[arg(long)]
        accept: Vec<String>,
        /// Write the verified record into the instance's kiln/regmap/<side>/ (only when every step is green)
        #[arg(long, requires = "name")]
        mark: bool,
        /// With --mark: replace a verified record of the same build (the old one stays as .json.bak)
        #[arg(long, requires = "mark")]
        replace: bool,
        /// A client record mirrored from this server build's verified record (owner ruling: no client is run for a
        /// proof): a row is ok only where the server proof has it ok and the client exe's layout of it is the server's.
        /// With --side client, --tree, the client's --new-exe and --server-exe (or --server-refl)
        #[arg(long, conflicts_with_all = ["name", "mark"])]
        mirror: Option<PathBuf>,
        /// With --mirror: the proven server build's exe, read as data and never run
        #[arg(long, requires = "mirror")]
        server_exe: Option<PathBuf>,
        /// With --mirror: the server exe's reflection dump instead of the exe
        #[arg(long, requires = "mirror")]
        server_refl: Option<PathBuf>,
        /// With --mirror: the offline client proof of the client-local rows (registry-client-offline, an earlier run's
        /// <out>/client-offline/client-offline.json) [default: made in <out>/client-offline when --archive is given and the regmap has such rows]
        #[arg(long, requires = "mirror")]
        client_offline: Option<PathBuf>,
        /// With --mirror: the client's game folder whose archive the client offline proof copies from (only read; a mod loader's
        /// .bak pair is the game's own)
        #[arg(long, requires = "mirror")]
        archive: Option<PathBuf>,
    },
    /// Back up the savegame folder to a timestamped tar.gz in the backup dir
    Backup { name: String },
    /// (Windows) Supervise a plain dedicated server: start it windowless, start it again after a restart Kiln.Admin
    /// asked for or a crash (the backoff and limit of its kiln/data/kiln-admin/supervisor.json; SteamCMD first when
    /// asked); Ctrl-C stops it with its save. On Linux the systemd unit kiln@<name> does this
    Supervise {
        /// The server folder (enshrouded_server.exe)
        dir: PathBuf,
        /// The SteamCMD for updates before a restart: steamcmd.exe or its folder [default: steamcmd on PATH]
        #[arg(long)]
        steamcmd: Option<PathBuf>,
    },
    /// Run a command line on the running server as the console (Kiln's console folder) and print its output
    Cmd {
        /// Instance name, or a path to a server folder (e.g. ~/srv/enshrouded/labs/api)
        name: String,
        /// The command line ("time set 7", "/help"); several words are joined with spaces
        #[arg(required = true, num_args = 1.., allow_hyphen_values = true)]
        line: Vec<String>,
        /// Run as another source: console | remote:<name>[:user] | steam:<SteamID64>[:name] | player:<name>
        #[arg(long = "as", value_name = "SOURCE")]
        source: Option<String>,
        /// Print completions for the (partial) line instead of running it
        #[arg(long)]
        complete: bool,
        /// Print the raw result JSON
        #[arg(long)]
        json: bool,
        /// Seconds to wait for the answer
        #[arg(long, default_value_t = 15)]
        timeout: u64,
    },
    /// List instances
    List,
    /// Write a support report: one zip with Kiln's logs, state files, the profile, listings of the game folder and a
    /// summary with findings; home folder, user and machine names, Steam ids and IP addresses are replaced
    Report {
        /// Instance name [default: --dir, else the client Steam knows]
        name: Option<String>,
        /// A server or client folder
        #[arg(long, conflicts_with = "name")]
        dir: Option<PathBuf>,
        /// The zip to write [default: ./kiln-report-<date>.zip]
        #[arg(long)]
        out: Option<PathBuf>,
        /// Print summary.txt instead of writing the zip
        #[arg(long, conflicts_with = "out")]
        print: bool,
        /// Leave out another mod's own file (its path in the zip, e.g. game/BuildingTools.log; repeatable), or
        /// `other-mods` for all of them. Kiln's own logs, its settings and the listings always stay in
        #[arg(long, value_name = "PATH")]
        exclude: Vec<String>,
        /// Print what the report holds (each file, its size and what was replaced in it) instead of writing the zip
        #[arg(long, conflicts_with_all = ["out", "print"])]
        contents: bool,
    },
    /// Runtime bundles: create, verify, install into a game folder, uninstall (docs/kiln/launcher/bundle.md)
    Bundle {
        #[command(subcommand)]
        cmd: BundleCmd,
    },
    /// Kiln in the game client: status, install, uninstall, profile activation, play-once (never Steam's config)
    Client {
        #[command(subcommand)]
        cmd: ClientCmd,
    },
    #[cfg(feature = "cook")]
    /// Prepare assets for enabled mods in the active client profile. Close the game first. Cooking needs Python
    Cook {
        /// Client folder [default: the client Steam knows]
        #[arg(long)]
        dir: Option<PathBuf>,
        /// Cook just this mod again, even if its assets are current
        #[arg(long = "mod")]
        mod_id: Option<String>,
        /// Check the activated profile without starting a tool (exit 0 if ready, 1 if due, 2 on error)
        #[arg(long, conflicts_with_all = ["mod_id", "real"])]
        check: bool,
        /// Allow the real Steam client folder
        #[arg(long)]
        real: bool,
    },
    /// The registry stage's plans: status, and a rollback of the next start to the previous (last good) plan
    Registry {
        #[command(subcommand)]
        cmd: RegistryCmd,
    },
    /// The launcher's mod library ($KILN_DATA_DIR or ~/.local/share/kiln): import, list, remove
    Library {
        #[command(subcommand)]
        cmd: LibraryCmd,
    },
    /// The launcher's profiles: create, list, delete, add mods and switch them on or off, show with the resolved load
    /// order
    Profile {
        #[command(subcommand)]
        cmd: ProfileCmd,
    },
    /// Crucible packs (.kilnpack): build from a profile, verify, install as an instance, update, diff, undo, uninstall,
    /// put the server part on a server folder
    Pack {
        #[command(subcommand)]
        cmd: pack::PackCmd,
    },
    /// Compare two tick-stats.jsonl files (before/after moving a mod's work into tasks): per-world step time and
    /// steps over budget, per-mod Pre/Post time and share of the step, and the tasks section when present (T12)
    TickCompare {
        /// The "before" tick-stats.jsonl (kiln/logs/tick-stats.jsonl of the first run)
        before: PathBuf,
        /// The "after" tick-stats.jsonl, same save and route as the first
        after: PathBuf,
        /// Print the report as one JSON document instead of the text tables
        #[arg(long)]
        json: bool,
    },
}

#[derive(Subcommand)]
enum LibraryCmd {
    /// Import folders, zips or DLLs (Kiln mods, native mods, EMF mods, plugins, bare DLLs)
    Import {
        #[arg(required = true)]
        paths: Vec<PathBuf>,
    },
    /// List the library (optionally one kind: kiln, native, plugin, emf); "(changed on disk)" marks an entry whose
    /// files were changed in its folder since its import
    List { kind: Option<String> },
    /// Use the changed files of an entry edited in its Library folder: kind:id[@version] (the newest by default)
    TakeOver { entry: String },
    /// Replace one native mod DLL in a profile; game follows at the next activation.
    ReplaceDll {
        entry: String,
        file: PathBuf,
        #[arg(long)]
        profile: String,
        /// Accept filename and detected-kind warnings.
        #[arg(long)]
        confirm: bool,
    },
    /// Roll a mod in a profile back to an earlier version an update kept: kind:id[@version] (the newest kept by
    /// default); the version rolled away from is kept. The game folder follows at the profile's next activation
    Rollback {
        profile: String,
        entry: String,
    },
    /// Remove library versions: kind:id[@version] (the newest by default; of two builds of one version, name one as
    /// `library list` shows its folder: kind:id@version+hash). Refused while a profile, a game's active profile or a
    /// play-once file still names one, unless --force; refused outright while a game runs (on a Mac kilnctl can't tell:
    /// close the game yourself)
    Remove {
        #[arg(required = true)]
        entries: Vec<String>,
        /// Every version of each entry, the ones kept for a roll back included (no @version then)
        #[arg(long)]
        all_versions: bool,
        /// Past every profile and game that names it, each named in the output; the profiles keep an entry whose files
        /// are gone
        #[arg(long)]
        force: bool,
        /// The mod's settings too, once its last version in the library goes; some mods store saved progress in them (a
        /// copy stays in the backups folder)
        #[arg(long)]
        settings: bool,
    },
}

/// Where `kilnctl gate status|conflicts|show|holds` reads: a server instance, a folder, else the client Steam knows.
#[derive(Args, Clone)]
struct GameAt {
    /// Server instance [default: --dir, else the client Steam knows]
    name: Option<String>,
    /// A server or client folder
    #[arg(long, conflicts_with = "name")]
    dir: Option<PathBuf>,
}

#[derive(Subcommand)]
enum GateCmd {
    /// The Gate's live side of the last report (registry.json "gate"): holds, the turn and its cost, queue, budgets, and
    /// what became of removed mods' values
    Status {
        #[command(flatten)]
        at: GameAt,
        /// Print registry.json's Gate members as JSON
        #[arg(long)]
        json: bool,
    },
    /// Who touches what: definitions where old-SDK layers lie below new ones, live values (holds, one-time writes),
    /// removed mods' outcomes, events and actions, raw entries, other loaders, assets, declared registries [default: all]
    Conflicts {
        #[command(flatten)]
        at: GameAt,
        #[arg(long)]
        definitions: bool,
        #[arg(long)]
        instance: bool,
        #[arg(long)]
        removals: bool,
        #[arg(long)]
        raw: bool,
        #[arg(long)]
        events: bool,
        #[arg(long)]
        loaders: bool,
        #[arg(long)]
        declared: bool,
        #[arg(long)]
        assets: bool,
    },
    /// One field: registry.json's rows for it, and with the server running one key's journal (the value before the first
    /// mod's write, Kiln's last value, the writers and holds, the game's own changes) through the control folder
    Show {
        /// <registry>[<key>].<field> ("creatureState[e:12.3].health", "items[game:wood].maxStack") or <registry>.<field>
        reference: String,
        #[command(flatten)]
        at: GameAt,
        /// Ask the running game through its control folder even for --dir or a client (a server instance is asked when
        /// it runs)
        #[arg(long)]
        live: bool,
    },
    /// Every held field (pin, min, max, range) with its owner, cadence and removal choice
    Holds {
        #[command(flatten)]
        at: GameAt,
        /// Only this mod's holds
        #[arg(long = "mod", value_name = "ID")]
        mod_id: Option<String>,
    },
    /// The lab gate, by its explicit name (for an instance called status, conflicts, show, holds or lab)
    Lab {
        name: String,
        #[arg(long)]
        baseline: bool,
        #[command(flatten)]
        gate: GateArgs,
    },
}

#[derive(Subcommand)]
enum RegistryCmd {
    /// The plan the last start ran on, the previous (last good) plan, a rollback in effect or asked for (read-only)
    Status {
        /// Server instance [default: --dir, else the client Steam knows]
        name: Option<String>,
        /// A server or client folder
        #[arg(long, conflicts_with = "name")]
        dir: Option<PathBuf>,
    },
    /// Start the next boot on the previous (last good) registry plan: its mods' edits as they were then, every start
    /// after it too until --clear. Says what changes back; never touches saves. The start refuses the plan whole (and
    /// runs the mods' current edits) when one of its mods is not loaded at the plan's version
    Rollback {
        /// Server instance [default: --dir, else the client Steam knows]
        name: Option<String>,
        /// A server or client folder
        #[arg(long, conflicts_with = "name")]
        dir: Option<PathBuf>,
        /// Roll back to this plan (a hash in kiln/data/content/registry/plans) instead of the previous one
        #[arg(long)]
        to: Option<String>,
        /// Remove the rollback: the next start runs on the mods' current registry edits again
        #[arg(long, conflicts_with_all = ["to", "dry_run"])]
        clear: bool,
        /// Say what would change back; write nothing
        #[arg(long)]
        dry_run: bool,
        /// Allow a folder inside a Steam library (the real game)
        #[arg(long)]
        real: bool,
    },
    /// Effect replay of ShroudForge and EML packages (opt-in per package): Kiln records each package's effect on the
    /// registry by default; an opted-in package is replayed from that record after a game update when its Lua no longer
    /// runs. Without --opt-in/--opt-out: what the opt-in file holds and what the last start did with each package
    Replay {
        /// Server instance [default: --dir, else the client Steam knows]
        name: Option<String>,
        /// A server or client folder
        #[arg(long, conflicts_with = "name")]
        dir: Option<PathBuf>,
        /// Opt this package in: shroudforge:<id>, eml:<id>, or an <id> the last start names once
        #[arg(long, value_name = "MOD", conflicts_with = "opt_out")]
        opt_in: Option<String>,
        /// Opt this package out (its effect is still recorded, never replayed)
        #[arg(long, value_name = "MOD")]
        opt_out: Option<String>,
        /// Allow a folder inside a Steam library (the real game)
        #[arg(long)]
        real: bool,
    },
}

#[derive(Subcommand)]
enum ProfileCmd {
    /// A new profile (the id comes from the name)
    Create {
        name: String,
        /// Copy the mods and configs of this profile
        #[arg(long)]
        copy_from: Option<String>,
    },
    /// Add library mods: kind:id[@version] (the newest version by default)
    Add {
        profile: String,
        #[arg(required = true)]
        mods: Vec<String>,
        /// Add them switched off
        #[arg(long)]
        disabled: bool,
    },
    /// The profile's mods and what would load
    Show {
        profile: String,
        #[arg(long, default_value = "client")]
        side: String,
    },
    /// The profiles: mods by kind, when each changed, and the games it is active on
    List,
    /// Delete a profile: its folder (its mods' settings, its own worlds and characters if it has any) moves to
    /// <data>/backups/profiles/, the library keeps the mods. Refused while a game has it active
    Delete { profile: String },
    /// Drop mods from a profile: kind:id (the library keeps its copies)
    Remove {
        profile: String,
        #[arg(required = true)]
        mods: Vec<String>,
    },
    /// Switch mods of a profile on: kind:id (a paired settings mod only when it is named too)
    Enable {
        profile: String,
        #[arg(required = true)]
        mods: Vec<String>,
    },
    /// Switch mods of a profile off: kind:id (they stay in the profile; a paired settings mod only when named too)
    Disable {
        profile: String,
        #[arg(required = true)]
        mods: Vec<String>,
    },
}

#[derive(Subcommand)]
enum BundleCmd {
    /// Zip a staging folder (tools/package/stage.sh) into kiln-runtime-<version>+<date>.<git>.zip, deterministically
    Create {
        /// Staging folder: kiln-runtime.json + one folder per component
        stage: PathBuf,
        /// Output folder
        #[arg(long, default_value = "dist")]
        out: PathBuf,
        /// Git id in the version [default: the source tree's HEAD]
        #[arg(long)]
        git: Option<String>,
        /// Commit time (unix seconds) for entry times and "created" [default: HEAD's commit time]
        #[arg(long)]
        epoch: Option<i64>,
    },
    /// Check every file's size and sha256 against kiln-runtime.json, and that the zip or folder holds nothing else
    Verify {
        /// The bundle: its zip, or the folder it was unpacked to (kiln-runtime.json at its root)
        bundle: PathBuf,
    },
    /// Install or upgrade a bundle into a game folder (client or server, by its exe); writes kiln/.install.json
    Install {
        /// The bundle: its zip, or the folder it was unpacked to (kiln-runtime.json at its root)
        bundle: PathBuf,
        /// The game folder (the one with enshrouded.exe or enshrouded_server.exe)
        #[arg(long)]
        dir: PathBuf,
        /// Components, comma separated: an explicit choice (defaults left out stay off on later upgrades) [default: the
        /// bundle's defaults for the side; an upgrade keeps the installed set and adds new or newly default components
        /// that were not turned off]
        #[arg(long, value_delimiter = ',')]
        components: Option<Vec<String>>,
        /// Components to leave out on purpose, comma separated (they stay off on later upgrades): with --components the
        /// ones it leaves out that should count as turned off; without it, the upgrade's own choice less these. GreenEye
        /// support (greeneye) counts as off only when named here: a --components list from before it was a part of its
        /// own (core brought it) keeps it
        #[arg(long, value_delimiter = ',')]
        without: Vec<String>,
        /// Move ShroudForge's proxies to the backup instead of refusing (never chained)
        #[arg(long)]
        switch_from_shroudforge: bool,
        /// Allow a folder inside a Steam library (the real game)
        #[arg(long)]
        real: bool,
    },
    /// Remove an installed bundle, restore what it replaced byte-identically, keep kiln/
    Uninstall {
        #[arg(long)]
        dir: PathBuf,
        /// Allow a folder inside a Steam library (the real game)
        #[arg(long)]
        real: bool,
    },
}

#[derive(Subcommand)]
enum ClientCmd {
    /// What is installed, the proxy, the active profile, running?, Steam's launch options (read-only), the last boot
    Status {
        /// Client folder [default: the client Steam knows]
        #[arg(long)]
        dir: Option<PathBuf>,
    },
    /// Install or upgrade a runtime bundle into the client folder
    Install {
        /// The bundle: its zip, or the folder it was unpacked to (kiln-runtime.json at its root)
        bundle: PathBuf,
        #[arg(long)]
        dir: Option<PathBuf>,
        /// Components, comma separated: an explicit choice, as for `bundle install` [default: the defaults; an
        /// upgrade keeps the installed set and adds new or newly default components that were not turned off]
        #[arg(long, value_delimiter = ',')]
        components: Option<Vec<String>>,
        /// Components to leave out on purpose, as for `bundle install` (`--without greeneye`: no GreenEye support)
        #[arg(long, value_delimiter = ',')]
        without: Vec<String>,
        #[arg(long)]
        switch_from_shroudforge: bool,
        /// Allow the real Steam client folder
        #[arg(long)]
        real: bool,
    },
    /// Uninstall: restores the original dinput8.dll byte-identically, keeps kiln/
    Uninstall {
        #[arg(long)]
        dir: Option<PathBuf>,
        #[arg(long)]
        real: bool,
    },
    /// Activate a launcher profile for the client (kiln/profile.json, chain.ini [profile], <configDir>/native.json)
    Activate {
        /// Profile id (<data>/profiles/<id>)
        profile: Option<String>,
        /// Back to the legacy layout (kiln/mods)
        #[arg(long, conflicts_with = "profile")]
        deactivate: bool,
        #[arg(long)]
        dir: Option<PathBuf>,
        #[arg(long)]
        real: bool,
    },
    /// Write kiln/play-once.ini for the next start only: vanilla | no-mods | profile (--profile) | clear
    PlayOnce {
        mode: String,
        /// mode profile: the profile to boot once
        #[arg(long)]
        profile: Option<String>,
        #[arg(long)]
        dir: Option<PathBuf>,
        #[arg(long)]
        real: bool,
    },
}

fn dispatch(cmd: Cmd) -> anyhow::Result<i32> {
    use config::load;
    #[cfg(target_os = "linux")]
    let _cache = match &cmd {
        Cmd::Update { dry_run, .. } => sigport::retention::reader(!dry_run),
        Cmd::Port { .. } | Cmd::Gate { cmd: None | Some(GateCmd::Lab { .. }), .. } => sigport::retention::reader(true),
        Cmd::Regproof { .. } => sigport::retention::reader(false),
        _ => None,
    };
    match cmd {
        #[cfg(unix)]
        Cmd::Control { cmd } => return control::run(cmd),
        Cmd::Init { name, dir, port, wine, prefix, backup_dir, policy, samples, kiln_source, kiln_build, force } => {
            let policy = policy.into();
            ops::init(ops::InitArgs { name, dir, port, wine, prefix, backup_dir, policy, samples, kiln_source, kiln_build, force })?
        }
        Cmd::Install { name, reflink_from } => ops::install(&load(&name)?, reflink_from.as_deref())?,
        Cmd::Prefix { name } => ops::prefix(&load(&name)?)?,
        Cmd::Deploy { name, from, samples, build, bundle } => match bundle {
            Some(bundle) => ops::deploy_bundle(&load(&name)?, &bundle, samples)?,
            None => ops::deploy(&load(&name)?, from.as_deref(), samples, build)?,
        },
        Cmd::Preflight { name } => return ops::preflight_cmd(&load(&name)?),
        Cmd::Run { name } => return run::run(&load(&name)?),
        Cmd::Start { name, systemd, timeout } => ops::start(&load(&name)?, systemd, Duration::from_secs(timeout))?,
        Cmd::Stop { name, timeout } => drop(ops::stop(&load(&name)?, timeout.map(Duration::from_secs))?),
        Cmd::Status { name } => return ops::status(&load(&name)?),
        Cmd::BuildPacks { name } => return buildpacks::run(&load(&name)?),
        Cmd::Logs { name, lines, follow, kiln, run } => ops::logs(&load(&name)?, lines, follow, kiln, run)?,
        Cmd::Update { name, no_start, timeout, dry_run, new_exe, old, no_port, no_gate, no_mark, gate } => {
            let flow = ops::FlowArgs { gate: !no_gate, mark: !no_mark, defs: None, gate_opts: gate.opts() };
            ops::update(&load(&name)?, ops::UpdateArgs {
                no_start, timeout: Duration::from_secs(timeout), dry_run, new_exe, old_exe: old, no_port, flow,
            })?
        }
        Cmd::Port { name, old, new, defs, no_gate, mark, gate } => {
            let flow = ops::FlowArgs { gate: !no_gate, mark, defs, gate_opts: gate.opts() };
            return ops::port_cmd(&load(&name)?, old, new, &flow);
        }
        Cmd::Gate { cmd, name, baseline, gate } => match cmd {
            Some(GateCmd::Lab { name, baseline, gate }) => return ops::gate_cmd(&load(&name)?, &gate.opts(), baseline),
            Some(c) => return gate_cli(c),
            None => match name {
                Some(name) => return ops::gate_cmd(&load(&name)?, &gate.opts(), baseline),
                None => anyhow::bail!("kilnctl gate <name> boots the lab gate; kilnctl gate status|conflicts|show|holds read the Gate's Conflicts (--help)"),
            },
        },
        Cmd::Regproof {
            name, side, tree, new_exe, old_exe, new_refl, old_refl, record, ids, prev_ids, evidence, game_build, steam_build, out,
            first_build, accept, mark, replace, mirror, server_exe, server_refl, client_offline, archive, carry_from,
        } => {
            return regproof::cli(regproof::CliArgs {
                name, side, tree, new_exe, old_exe, new_refl, old_refl, record, ids, prev_ids, evidence, game_build, steam_build, out,
                first_build, accept, mark, replace, mirror, server_exe, server_refl, client_offline, archive, carry_from,
            });
        }
        Cmd::Backup { name } => {
            ops::backup(&load(&name)?)?;
        }
        Cmd::Supervise { dir, steamcmd } => return supervise::run(&dir, steamcmd.as_deref()),
        Cmd::List => ops::list()?,
        Cmd::Report { name, dir, out, print, exclude, contents } => return report::run(report::ReportArgs { name, dir, out, print, exclude, contents }),
        Cmd::Bundle { cmd } => {
            return match cmd {
                BundleCmd::Create { stage, out, git, epoch } => bundle::create(&stage, &out, git, epoch),
                BundleCmd::Verify { bundle } => bundle::verify(&bundle),
                BundleCmd::Install { bundle, dir, components, without, switch_from_shroudforge, real } => {
                    bundle::install_cmd(bundle::InstallArgs { bundle, dir, components, without, switch_from_shroudforge, real })
                }
                BundleCmd::Uninstall { dir, real } => bundle::uninstall_cmd(&dir, real),
            };
        }
        Cmd::Library { cmd } => {
            return match cmd {
                LibraryCmd::Import { paths } => profiles::import(paths),
                LibraryCmd::List { kind } => profiles::list(kind),
                LibraryCmd::TakeOver { entry } => profiles::take_over(&entry),
                LibraryCmd::ReplaceDll { entry, file, profile, confirm } => profiles::replace_dll(&profile, &entry, &file, confirm),
                LibraryCmd::Rollback { profile, entry } => profiles::rollback(&profile, &entry),
                LibraryCmd::Remove { entries, all_versions, force, settings } => profiles::remove(&entries, all_versions, force, settings),
            };
        }
        Cmd::Registry { cmd } => {
            return match cmd {
                RegistryCmd::Status { name, dir } => registry::status(name, dir),
                RegistryCmd::Rollback { name, dir, to, clear, dry_run, real } => {
                    registry::rollback(registry::RollbackArgs { name, dir, to, clear, dry_run, real })
                }
                RegistryCmd::Replay { name, dir, opt_in, opt_out, real } => registry::replay(name, dir, opt_in, opt_out, real),
            };
        }
        Cmd::Profile { cmd } => {
            return match cmd {
                ProfileCmd::Create { name, copy_from } => profiles::create(&name, copy_from),
                ProfileCmd::Add { profile, mods, disabled } => profiles::add(&profile, &mods, disabled),
                ProfileCmd::Show { profile, side } => profiles::show(&profile, &side),
                ProfileCmd::List => profiles::list_profiles(),
                ProfileCmd::Delete { profile } => profiles::delete(&profile),
                ProfileCmd::Remove { profile, mods } => profiles::drop_mods(&profile, &mods),
                ProfileCmd::Enable { profile, mods } => profiles::set_enabled(&profile, &mods, true),
                ProfileCmd::Disable { profile, mods } => profiles::set_enabled(&profile, &mods, false),
            };
        }
        #[cfg(feature = "cook")]
        Cmd::Cook { dir, mod_id, check, real } => {
            return if check { cook::check(dir) } else { cook::run(dir, mod_id, real) };
        }
        Cmd::Pack { cmd } => return pack::run(cmd),
        Cmd::Client { cmd } => {
            return match cmd {
                ClientCmd::Status { dir } => client::status(dir),
                ClientCmd::Install { bundle, dir, components, without, switch_from_shroudforge, real } => {
                    client::install(&bundle, dir, components, without, switch_from_shroudforge, real)
                }
                ClientCmd::Uninstall { dir, real } => client::uninstall(dir, real),
                ClientCmd::Activate { profile, deactivate, dir, real } => client::activate(profile, deactivate, dir, real),
                ClientCmd::PlayOnce { mode, profile, dir, real } => client::play_once(&mode, profile, dir, real),
            };
        }
        Cmd::TickCompare { before, after, json } => {
            return tick_compare::run(tick_compare::TickCompareArgs { before, after, json });
        }
        Cmd::Cmd { name, line, source, complete, json, timeout } => {
            return console::run(console::CmdArgs {
                target: name,
                line: line.join(" "),
                source,
                complete,
                json,
                timeout: Duration::from_secs(timeout),
            });
        }
    }
    Ok(0)
}

/// `kilnctl gate status|conflicts|show|holds` (gate_report.rs): read-only; exit 0, or 1 on an error.
fn gate_cli(cmd: GateCmd) -> anyhow::Result<i32> {
    let game = |at: &GameAt| registry::game_of(at.name.as_deref(), at.dir.as_deref(), false, false);
    let print = |lines: Vec<String>| {
        for l in lines {
            println!("{l}");
        }
    };
    match cmd {
        GateCmd::Status { at, json } => {
            let doc = gate_report::read(&game(&at)?)?;
            if json {
                let members: serde_json::Map<String, serde_json::Value> = ["gate", "instance", "raw", "events", "actions", "loaders", "declared"]
                    .iter()
                    .filter_map(|k| doc.get(*k).map(|v| (k.to_string(), v.clone())))
                    .collect();
                println!("{}", serde_json::to_string_pretty(&members)?);
            } else {
                print(gate_report::status_lines(&doc)?);
            }
        }
        GateCmd::Conflicts { at, definitions, instance, removals, raw, events, loaders, declared, assets } => {
            let doc = gate_report::read(&game(&at)?)?;
            print(gate_report::conflicts_lines(&doc, gate_report::Sections { definitions, instance, removals, raw, events, loaders, declared, assets })?);
        }
        GateCmd::Holds { at, mod_id } => print(gate_report::holds_lines(&gate_report::read(&game(&at)?)?, mod_id.as_deref())?),
        GateCmd::Show { reference, at, live } => {
            let dir = game(&at)?;
            let running = live || at.name.as_deref().is_some_and(|n| config::load(n).ok().and_then(|i| procs::find_server(&i.prefix)).is_some());
            if running {
                match kiln_manage::control::send(&dir, &format!("gate show {reference}"), Duration::from_secs(10)) {
                    Ok(r) if r["ok"] == true => {
                        print(gate_report::show_live_lines(&r["data"]));
                        return Ok(0);
                    }
                    Ok(r) => println!("live: {}", r["message"].as_str().unwrap_or("refused")),
                    Err(e) => println!("live: the game did not answer ({}); the last report's rows:", e.message),
                }
            }
            print(gate_report::show_offline_lines(&gate_report::read(&dir)?, &reference)?);
        }
        GateCmd::Lab { .. } => unreachable!("dispatched before"),
    }
    Ok(0)
}

/// What a command does with the launcher's data root (lock.rs), decided once here. Every command is named: a new one has
/// to say whether it uses the root. Whole: `kiln_manage` calls that take the data folder (`bundle::data_dirs()`,
/// `game::inspect`, which locates it for the path mode, and the support report), and `backup`, whose `backup_dir` may
/// lie inside it. None: the instance files (Kiln's config folder), the server folder, the Wine prefix and Kiln's state
/// folder (gate results, the exe cache) only; among them the long runs (`run`, `start`, `stop`, `logs --follow`, `port`,
/// `gate`, `install`, `prefix`), which would otherwise block a launcher's move for hours. Part: `update` runs SteamCMD,
/// the port, the gate and a start (no root), and a savegame backup (the lock for that step only).
fn data_use(cmd: &Cmd) -> lock::Use {
    use lock::Use;
    match cmd {
        Cmd::Init { .. } | Cmd::Install { .. } | Cmd::Prefix { .. } | Cmd::Preflight { .. } | Cmd::Run { .. } => Use::None,
        // a long-running daemon on the server folder; an add or removal takes the Library's own locks
        #[cfg(unix)]
        Cmd::Control { .. } => Use::None,
        Cmd::Start { .. } | Cmd::Stop { .. } | Cmd::Status { .. } | Cmd::Logs { .. } | Cmd::Port { .. } | Cmd::Gate { .. } => Use::None,
        // the server folder's kiln/packs only
        Cmd::BuildPacks { .. } => Use::None,
        Cmd::List | Cmd::Cmd { .. } | Cmd::TickCompare { .. } | Cmd::Regproof { .. } | Cmd::Supervise { .. } => Use::None,
        // the game folder's kiln/state and kiln/data only (a server's or a client's), never the launcher's data root
        Cmd::Registry { .. } => Use::None,
        Cmd::Deploy { bundle, .. } => if bundle.is_some() { Use::Whole } else { Use::None },
        Cmd::Update { .. } => Use::Part,
        Cmd::Backup { .. } | Cmd::Report { .. } | Cmd::Library { .. } | Cmd::Profile { .. } | Cmd::Client { .. } => Use::Whole,
        // the cook tools are unpacked under the data root, and the game's profile says which mods to cook
        #[cfg(feature = "cook")]
        Cmd::Cook { .. } => Use::Whole,
        Cmd::Pack { cmd } => if pack::uses_data(cmd) { Use::Whole } else { Use::None },
        Cmd::Bundle { cmd } => match cmd {
            BundleCmd::Create { .. } | BundleCmd::Verify { .. } => Use::None,
            BundleCmd::Install { .. } | BundleCmd::Uninstall { .. } => Use::Whole,
        },
    }
}

fn with_game_closed<T>(confirmed: bool, work: impl FnOnce() -> T) -> T {
    kiln_manage::proc::with_closed_check(if confirmed { || Ok(()) } else { || {
        Err(kiln_manage::Error::new(kiln_manage::ErrorCode::ConsentRequired,
            "Kiln can't check which programs are running. Close Enshrouded and any local server, then run this command again with --game-closed.")
            .with_detail(serde_json::json!({ "kind": "processTableUnavailable" })))
    } }, work)
}

/// The command line. `version`: Kiln's, `kiln_stamp::version!()` of the program (main.rs).
pub fn main(version: &'static str) -> ExitCode {
    kiln_manage::buildinfo::set(version);
    let args = std::env::args_os();
    #[cfg(feature = "cook")]
    let args: Vec<_> = args.collect();
    // `kilnctl --cook-clips|--cook-models|--cook-sounds`: the compiled workers the cook tools drive, as `kiln` and the
    // launcher answer them. On raw OS strings (never panics on a non-UTF-8 argv[0]) and before the command line is read
    // or the data folder is locked: a worker its own cook started must take neither, or it would wait for that cook.
    #[cfg(feature = "cook")]
    {
        if kiln_manage::cookclips::is_cli_arg_os(&args) {
            std::process::exit(kiln_manage::cookclips::run_stdio());
        }
        if kiln_manage::cookmodels::is_cli_arg_os(&args) {
            std::process::exit(kiln_manage::cookmodels::run_stdio());
        }
        if kiln_manage::cooksounds::is_cli_arg_os(&args) {
            std::process::exit(kiln_manage::cooksounds::run_stdio());
        }
    }
    // Server starts and supervised restarts use the same compiled workers as a manual cook.
    #[cfg(feature = "cook")]
    if let Ok(exe) = std::env::current_exe() { kiln_manage::cookclips::set_helper(exe); }
    let cli = Cli::parse_from(args);
    // (feature sfi: kiln-mode activations run the archive inspector the Kiln installed in each game
    // folder brought, its version and SHA-256 from that install: kiln_manage::sfi_inspection::Installed)
    #[cfg(feature = "sfi")]
    kiln_manage::profile::sfi::use_installed_inspector();
    // For scripts, a failed check (including a busy data folder) must not look like a cook is due.
    let failure = match &cli.cmd {
        #[cfg(feature = "cook")]
        Cmd::Cook { check: true, .. } => ExitCode::from(2),
        _ => ExitCode::FAILURE,
    };
    // the data folder's lock, before the command does anything, for as long as it runs (dropped after dispatch)
    let _held = match data_use(&cli.cmd) {
        lock::Use::Whole => match lock::hold() {
            Ok(h) => Some(h),
            Err(e) => {
                eprintln!("kilnctl: error: {e:#}");
                return failure;
            }
        },
        lock::Use::None | lock::Use::Part => None,
    };
    match with_game_closed(cli.game_closed, || dispatch(cli.cmd)) {
        Ok(code) => ExitCode::from(code.clamp(0, 255) as u8),
        Err(e) => {
            eprintln!("kilnctl: error: {e:#}");
            failure
        }
    }
}

#[cfg(test)]
mod data_use_tests {
    use super::*;
    use lock::Use;

    #[test]
    fn process_table_confirmation_flag_works_before_or_after_a_command() {
        for args in [
            &["kilnctl", "client", "status"][..],
            &["kilnctl", "--game-closed", "install", "test"],
            &["kilnctl", "client", "install", "bundle", "--dir", "/g", "--game-closed"],
        ] {
            let cli = Cli::try_parse_from(args).unwrap();
            assert_eq!(cli.game_closed, args.contains(&"--game-closed"));
            with_game_closed(cli.game_closed, || {
                let unknown = kiln_manage::Error::new(kiln_manage::ErrorCode::ConsentRequired, "cannot check")
                    .with_detail(serde_json::json!({ "kind": "processTableUnavailable" }));
                let result = kiln_manage::proc::for_change::<bool>(Err(unknown));
                if cli.game_closed { assert!(!result.unwrap()); }
                else { assert!(result.unwrap_err().message.contains("--game-closed")); }
                assert!(kiln_manage::proc::for_change(Ok(true)).unwrap());
            });
        }
    }

    fn use_of(args: &[&str]) -> Use {
        let cli = Cli::try_parse_from(std::iter::once("kilnctl").chain(args.iter().copied())).unwrap();
        data_use(&cli.cmd)
    }

    #[cfg(feature = "cook")]
    #[test]
    fn cook_checks_and_writes_are_distinct() {
        let cli = Cli::try_parse_from(["kilnctl", "cook", "--mod", "forge", "--real", "--dir", "my game"]).unwrap();
        assert_eq!(data_use(&cli.cmd), Use::Whole);
        assert!(matches!(cli.cmd, Cmd::Cook { dir: Some(dir), mod_id: Some(id), real: true, check: false }
            if dir == PathBuf::from("my game") && id == "forge"));
        assert_eq!(use_of(&["cook", "--check"]), Use::Whole);
        for flag in ["--real", "--mod=forge"] {
            let err = Cli::try_parse_from(["kilnctl", "cook", "--check", flag]).err().unwrap();
            assert_eq!(err.kind(), clap::error::ErrorKind::ArgumentConflict);
        }
    }

    /// The lock for what uses the data root; none for the long runs on the server folder; one step of an update.
    #[test]
    fn commands_hold_the_lock_as_long_as_they_use_the_data_root() {
        for args in [
            &["profile", "create", "p"][..], &["profile", "show", "p"], &["library", "list"], &["library", "import", "x.zip"], &["library", "take-over", "eml:x"],
            &["client", "status"], &["deploy", "s", "--bundle", "k.zip"], &["bundle", "install", "k.zip", "--dir", "/g"],
            &["deploy", "s", "--bundle", "kiln-runtime-0.2.0"], &["bundle", "install", "kiln-runtime-0.2.0", "--dir", "/g"],
            &["client", "install", "kiln-runtime-0.2.0", "--dir", "/g"],
            &["bundle", "uninstall", "--dir", "/g"], &["backup", "s"], &["report"],
            &["pack", "install", "p.kilnpack", "--yes"], &["pack", "update", "p", "p.kilnpack"], &["pack", "build", "p", "--version", "1.0.0"], &["pack", "list"],
            // Pack Studio's pack source commands (they read and write the source's profile)
            &["pack", "init", "dir", "--name", "Ember run", "--profile", "p"], &["pack", "add", "dir", "eml:loot@1.0.0", "mod.zip"],
            &["pack", "capture-settings", "dir", "--take", "a.json:range@client"], &["pack", "lint", "dir"], &["pack", "credits", "dir", "--set", "a=Me,https://x.y"],
            &["pack", "publish", "dir", "--public", "--yes"], &["pack", "build", "./dir"],
        ] {
            assert_eq!(use_of(args), Use::Whole, "{args:?}");
        }
        for args in [
            &["run", "s"][..], &["start", "s"], &["stop", "s"], &["logs", "s", "--follow"], &["port", "s"], &["gate", "s"], &["build-packs", "s"],
            &["install", "s"], &["prefix", "s"], &["status", "s"], &["list"], &["deploy", "s"], &["bundle", "verify", "k.zip"],
            &["bundle", "verify", "kiln-runtime-0.2.0"],
            &["cmd", "s", "help"], &["tick-compare", "a.jsonl", "b.jsonl"], &["pack", "verify", "p.kilnpack"],
            &["pack", "check", "p.kilnpack"], &["pack", "check", "--index", "i.json", "--files", "f"],
            &["regproof", "s"], &["regproof", "--tree", "k", "--new-exe", "x"],
            &["registry", "status", "s"], &["registry", "rollback", "s"], &["registry", "rollback", "--dir", "/g", "--clear"],
            &["supervise", "/srv/e"], &["supervise", "/srv/e", "--steamcmd", "/opt/steamcmd"],
            &["gate", "lab", "s"], &["gate", "status", "s"], &["gate", "conflicts", "--dir", "/g", "--raw"], &["gate", "show", "x[k].y", "s"],
            &["gate", "holds", "--mod", "m"],
        ] {
            assert_eq!(use_of(args), Use::None, "{args:?}");
        }
        assert_eq!(use_of(&["update", "s"]), Use::Part);
    }

    /// The Gate's Conflicts commands sit beside the lab gate: `gate <name>` stays the lab gate, `gate lab <name>` its
    /// explicit form; the four words are the report's.
    #[test]
    fn gate_takes_its_report_subcommands_beside_the_lab_gate() {
        let parse = |args: &[&str]| Cli::try_parse_from(std::iter::once("kilnctl").chain(args.iter().copied()));
        match parse(&["gate", "myserver", "--baseline"]).unwrap().cmd {
            Cmd::Gate { cmd: None, name: Some(n), baseline: true, .. } => assert_eq!(n, "myserver"),
            _ => panic!("gate <name> is the lab gate"),
        }
        match parse(&["gate", "lab", "status"]).unwrap().cmd {
            Cmd::Gate { cmd: Some(GateCmd::Lab { name, .. }), .. } => assert_eq!(name, "status"),
            _ => panic!("gate lab <name>: the lab gate of any instance name"),
        }
        assert!(matches!(parse(&["gate", "status", "s"]).unwrap().cmd, Cmd::Gate { cmd: Some(GateCmd::Status { .. }), .. }));
        match parse(&["gate", "show", "creatureState[e:1.1].health", "--dir", "/g"]).unwrap().cmd {
            Cmd::Gate { cmd: Some(GateCmd::Show { reference, at, live: false }), .. } => {
                assert_eq!(reference, "creatureState[e:1.1].health");
                assert_eq!(at.dir.as_deref(), Some(std::path::Path::new("/g")));
            }
            _ => panic!("gate show <ref> --dir"),
        }
        assert!(matches!(parse(&["gate", "holds", "--mod", "m"]).unwrap().cmd, Cmd::Gate { cmd: Some(GateCmd::Holds { mod_id: Some(_), .. }), .. }));
        assert!(matches!(parse(&["gate", "conflicts", "--raw", "--events"]).unwrap().cmd,
            Cmd::Gate { cmd: Some(GateCmd::Conflicts { raw: true, events: true, instance: false, .. }), .. }));
        assert!(parse(&["gate", "status", "s", "--baseline"]).is_err(), "the lab gate's flags are not the report's");
    }

    /// The Docker image's manager starts `control serve --host docker --state …` and probes `--help` (exit 0).
    #[cfg(unix)]
    #[test]
    fn control_serve_as_the_image_starts_it() {
        let parse = |args: &[&str]| Cli::try_parse_from(std::iter::once("kilnctl").chain(args.iter().copied()));
        match parse(&["control", "serve", "--host", "docker", "--state", "/data/state/control"]).unwrap().cmd {
            Cmd::Control { cmd: control::ControlCmd::Serve { name: None, host, state: Some(st) } } => {
                assert_eq!(host, "docker");
                assert_eq!(st, std::path::PathBuf::from("/data/state/control"));
            }
            _ => panic!("control serve --host docker"),
        }
        let Err(help) = parse(&["control", "serve", "--help"]) else { panic!("--help prints the help") };
        assert_eq!(help.kind(), clap::error::ErrorKind::DisplayHelp);
        assert_eq!(help.exit_code(), 0);
    }
}
