// SPDX-License-Identifier: MIT
//! Offline library commands. A profile change requires a digest of the exact reviewed selection.
use crate::out;
use anyhow::{Context, Result};
use kiln_manage::library_install::{self as install, Mode};
use kiln_manage::library_tools::{self as tools, Artifact};
use kiln_manage::manifest::RunSide;
use kiln_manage::paths::DataDirs;
use serde_json::{Value, json};
use std::path::PathBuf;

#[derive(clap::Args)]
pub struct Args {
    #[command(subcommand)]
    command: Command,
}

#[derive(clap::Subcommand)]
enum Command {
    /// Show the owner and public members of manifests, folders, reference JSON or .kiln files.
    List { #[arg(required = true)] inputs: Vec<PathBuf> },
    /// Explain a declared member, e.g. market:api.quote.
    Show { input: PathBuf, member: String },
    /// Create a new portable reference from a local provider .kiln. Adds no dependency or runtime grant.
    Add {
        input: PathBuf,
        /// New .contract.json file in an existing directory. Never overwrite an old pin.
        #[arg(long)] out: PathBuf,
        /// Require these exact archive bytes, as a lowercase SHA-256.
        #[arg(long)] sha256: Option<String>,
        /// The current host provides the C# binding only.
        #[arg(long, default_value = "csharp")] language: String,
    },
    /// Explain the last recorded library bindings in a host's state/mods.json file.
    Status { input: PathBuf },
    /// Create a new isolated data folder with one empty profile. No launcher pointer or game changes.
    Init {
        #[arg(long)] workspace: PathBuf,
        #[arg(long, default_value = "Library review")] name: String,
    },
    /// Preview explicit files in an offline workspace. Only a matching --confirm writes the profile.
    Install {
        /// Explicit data folder containing the profile to edit. Never inferred from an installation.
        #[arg(long)] workspace: PathBuf,
        #[arg(long)] profile: String,
        /// Local lock document containing the selected .kiln names and SHA-256 hashes.
        #[arg(long)] lock: PathBuf,
        /// Repeat for every local source you want to select. No automatic downloads.
        #[arg(long, required = true)] source: Vec<String>,
        /// Confirmation printed by the preview for this exact profile, selection and content.
        #[arg(long)] confirm: Option<String>,
    },
    /// Recheck enabled managed files and requirements offline after a restart or interruption.
    Verify {
        #[arg(long)] workspace: PathBuf,
        #[arg(long)] profile: String,
        #[arg(long, value_parser = ["client", "server", "hosted"])] mode: String,
    },
    /// Verify the trusted Kiln.LibraryCheck companion beside this kiln binary offline.
    Checker {
        /// Require library-check/manifest.json and verify every shipped file hash (default in release builds).
        #[arg(long)]
        verify_bundle: bool,
    },
    /// Check a set of exact .kiln files offline. Repeat --server and --client for each selection.
    Offer {
        #[arg(long, required = true)] server: Vec<PathBuf>,
        #[arg(long, required = true)] client: Vec<PathBuf>,
    },
    /// Check static dependency edges in the supplied order. This cannot authorize a switch.
    Validate {
        #[arg(required = true)] inputs: Vec<PathBuf>,
        /// Model the client menu. The default is a dedicated server.
        #[arg(long)] client: bool,
        /// Model both the client menu and its hosted server.
        #[arg(long, conflicts_with = "client")] hosted: bool,
    },
    /// Check a provider update. Returns 1 if an original member is missing or incompatible.
    Diff { before: PathBuf, after: PathBuf },
    /// Show a member's history in the supplied order, oldest first. Reads local snapshots only.
    History { member: String, #[arg(required = true)] inputs: Vec<PathBuf> },
    /// Print a preview of a manifest with a pinned Gate generation. Writes no files.
    Migrate {
        input: PathBuf,
        /// Effective generation in the running process. Otherwise read the existing manifest.
        #[arg(long)] frozen: Option<u8>,
        /// Explicitly change the generation on restart.
        #[arg(long)] gate: Option<u8>,
    },
}

fn read(paths: &[PathBuf]) -> Result<Vec<Artifact>> {
    paths.iter().enumerate().map(|(i, p)| tools::inspect(p)
        .with_context(|| format!("Could not inspect library input {}", i + 1))).collect()
}

fn describe_target(target: &kiln_manage::community_libraries::Target, warnings: &[String]) {
    println!("Offline target  Kiln API {}, format {}, C# binding {}", target.api, target.format, target.binding);
    for reason in warnings { println!("  warning  {reason}"); }
}

pub fn run(args: Args, machine: bool) -> Result<i32> {
    let mut exit = 0;
    let value = match args.command {
        Command::Add { input, out, sha256, language } => {
            if language != "csharp" {
                return Err(kiln_manage::Error::new(kiln_manage::ErrorCode::Unsupported,
                    "Only the C# binding is available for these contracts. C and Lua adapters are unavailable.").into());
            }
            let pin = tools::add_reference(&input, &out, sha256.as_deref())?;
            if !machine {
                println!("Wrote {} public members from {} {} to {:?}.", pin.members, pin.owner, pin.version, out);
                println!("Archive SHA-256  {}", pin.archive_sha256);
                println!("Reference SHA-256  {}", pin.reference_sha256);
                println!("Check the reference into your project. Add a KilnLibraryReference item and declare the package and members you use in kiln.mod.json.");
            }
            serde_json::to_value(pin)?
        }
        Command::Init { workspace, name } => {
            let p = install::new_workspace(&workspace, &name)?;
            if !machine { println!("Created offline profile {} in {:?}.", p.id, workspace); }
            json!({"profile":p.id, "generation":p.generation, "mode":"offline"})
        }
        Command::Install { workspace, profile, lock, source, confirm } => {
            let dirs = DataDirs::at(workspace);
            if let Some(token) = confirm {
                let done = install::apply(&dirs, &profile, &lock, &source, &token)?;
                if !machine {
                    println!("Checked profile {profile} generation {}. No game files changed.", done.generation);
                    describe_target(&done.target, &done.warnings);
                    if done.restart_required && done.target.api == kiln_manage::community_libraries::FIXTURE_API {
                        println!("The offline test selection changed.");
                    }
                    else if done.restart_required { println!("Restart required. The host must still verify the packages."); }
                    else { println!("The profile already selected these exact packages."); }
                }
                serde_json::to_value(done)?
            } else {
                let plan = install::preview(&dirs, &profile, &lock, &source)?;
                if !machine {
                    println!("Preview only. Profile {profile} generation {}, {} layer, {:?}.", plan.generation, plan.layer, plan.mode);
                    for file in &plan.selection {
                        let old = file.previous.as_ref().map_or("absent".to_owned(), |m|
                            format!("{} {}{}", m.version, m.hash, if m.enabled { "" } else { " (disabled)" }));
                        println!("  {}  {old} → {}  source {}  {:?}", file.id, file.version, file.source, file.file);
                        println!("    {} bytes  SHA-256 {}", file.bytes, file.archive_sha256);
                        for need in &file.required_by { println!("    {need}"); }
                    }
                    println!("Static order  {}", plan.order.join(" → "));
                    describe_target(&plan.target, &plan.warnings);
                    if plan.restart_required && plan.target.api != kiln_manage::community_libraries::FIXTURE_API {
                        println!("Restart required after applying the selection.");
                    }
                    println!("Code and runtime admission remain unverified. Review the file sources.");
                    println!("To apply, repeat this command with --confirm {}", plan.confirmation);
                }
                serde_json::to_value(plan)?
            }
        }
        Command::Verify { workspace, profile, mode } => {
            let mode = match mode.as_str() { "client" => Mode::Client, "server" => Mode::Server,
                "hosted" => Mode::Hosted, _ => anyhow::bail!("Unknown profile role") };
            let receipt = install::verify(&DataDirs::at(workspace), &profile, mode)?;
            if !machine {
                println!("Profile {profile} generation {}. Enabled files checked offline. Runtime unverified.", receipt.generation);
                describe_target(&receipt.target, &receipt.warnings);
                println!("Static order  {}", receipt.order.join(" → "));
            }
            serde_json::to_value(receipt)?
        }
        Command::Checker { verify_bundle } => {
            let verified = install::verify_checker(verify_bundle)?;
            if !machine {
                let detail = if verified.manifest_verified {
                    format!("manifest verified, {} files", verified.files_verified)
                } else {
                    "dev companion without manifest".to_owned()
                };
                println!("Verified {} for Kiln {} (API {}, {}, {detail}).",
                    verified.checker.display(), verified.kiln, verified.api, verified.platform);
            }
            serde_json::to_value(verified)?
        }
        Command::Offer { server, client } => {
            let offer = kiln_manage::community_offers::Offer::read(&server, &client)?;
            if !machine {
                println!("Offline offer {}. CLR and runtime admission still need verification.", offer.revision());
                for (side, selection) in [("server", offer.server()), ("client", offer.client())] {
                    for (id, pin) in selection {
                        println!("  {side}  {id} {}  SHA-256 {}", pin.version, pin.sha256);
                    }
                }
                for (protocol, wire) in offer.protocols() {
                    println!("  required protocol {protocol}  wire {wire}");
                }
            }
            json!({ "offer": offer, "runtimeVerified": false, "published": false })
        }
        Command::Status { input } => {
            use std::io::Read;
            const MAX: u64 = 16 * 1024 * 1024;
            let mut bytes = Vec::new();
            let file = std::fs::File::open(input).context("Could not open state/mods.json")?;
            anyhow::ensure!(file.metadata()?.is_file(), "Expected a regular state/mods.json file");
            file.take(MAX + 1).read_to_end(&mut bytes)?;
            anyhow::ensure!(bytes.len() as u64 <= MAX, "State file exceeds 16 MiB");
            let state: kiln_manage::state::ModsJson = serde_json::from_slice(&bytes).context("Invalid managed mod state")?;
            anyhow::ensure!(state.format == 1, "Unknown managed state format");
            let reports: Vec<_> = state.mods.iter().filter_map(|p| p.library_report()).collect();
            if !machine {
                println!("Host snapshot, generation {}. Current availability is unverified.", state.generation);
                if reports.is_empty() { println!("No supported library reports in this snapshot."); }
                for report in &reports {
                    println!("{} {} on {} (Kiln {}, API {}, generation {})", report.owner, report.version,
                        report.side, report.build, report.api, report.generation);
                    for fact in &report.members {
                        println!("  {}{}", if fact.optional { "optional  " } else { "" }, fact.summary);
                        println!("    {}  {} {}  caller {}  executes as {}  calls {}  refusals {}  last {}",
                            fact.chain.join(" > "), fact.kind, fact.stage, fact.caller.as_deref().unwrap_or("-"),
                            fact.execution_owner, fact.calls, fact.refusals, fact.last_result.as_deref().unwrap_or("-"));
                        if let Some(denied) = &fact.last_call_refusal {
                            println!("    {}", denied.explanation());
                        }
                        for row in &fact.order {
                            println!("    {}. {} {}  priority {}  before {}  after {}  {}  calls {}",
                                row.position, row.owner, row.version, row.priority,
                                row.before.join(", "), row.after.join(", "), row.status, row.calls);
                            if row.unmatched_before != 0 || row.unmatched_after != 0 {
                                println!("       Unmatched order requests  before {}  after {}",
                                    row.unmatched_before, row.unmatched_after);
                            }
                        }
                        if !fact.aliases.is_empty() { println!("    Shared with {}", fact.aliases.join(", ")); }
                        if fact.truncated { println!("    Some order details omitted."); }
                    }
                    if report.truncated { println!("  Some members omitted."); }
                }
            }
            json!({"scope":"snapshot", "generation":state.generation, "libraries":reports})
        }
        Command::List { inputs } => {
            let artifacts = read(&inputs)?;
            if !machine {
                for a in &artifacts {
                    println!("{} {} ({})", a.id, a.version.as_deref().unwrap_or("public contract"), a.source);
                    for (direction, members) in [("provides", &a.provides), ("uses", &a.uses)] {
                        for m in members.values() {
                            let version = m.version.as_ref().or(m.range.as_ref()).map_or("", String::as_str);
                            println!("  {direction} {}  {} {version}{}", m.id, m.kind, if m.optional { " (optional)" } else { "" });
                        }
                    }
                }
            }
            json!({"packages":artifacts, "scope":"static"})
        }
        Command::Show { input, member } => {
            let a = tools::inspect(&input)?;
            let m = a.provides.get(&member).or_else(|| a.uses.get(&member))
                .with_context(|| format!("{} does not declare {member}", a.id))?;
            let shape: Value = serde_json::from_str(&m.canonical)?;
            let doc = json!({"source":a.source, "id":m.id, "version":m.version, "range":m.range,
                "shape":shape, "sha256":m.fingerprint, "scope":"static", "bindings":["csharp"]});
            if !machine { println!("{}", serde_json::to_string_pretty(&doc)?); }
            doc
        }
        Command::Validate { inputs, client, hosted } => {
            let side = if client || hosted { RunSide::Client } else { RunSide::Server };
            let result = tools::preview(&read(&inputs)?, side, hosted)?;
            if result.status == "Incompatible" { exit = 1; }
            if !machine {
                println!("{}  {}", result.status, result.remedy);
                println!("Static order  {}", result.order.join(" → "));
                for row in &result.rejected { println!("  {}  {}", row.id, row.reason); }
                for why in &result.optional { println!("  optional  {why}"); }
            }
            serde_json::to_value(result)?
        }
        Command::History { member, inputs } => {
            let artifacts = read(&inputs)?;
            let owner = &artifacts[0].id;
            anyhow::ensure!(artifacts.iter().all(|a| &a.id == owner), "Choose snapshots of a single owner");
            anyhow::ensure!(artifacts.iter().any(|a| a.provides.contains_key(&member)),
                "No supplied snapshot declares {member}");
            let mut history = Vec::new();
            if !machine {
                println!("## `{member}`");
                println!();
                println!("| Package | Member | Kind | Change |");
                println!("| --- | --- | --- | --- |");
            }
            for (index, item) in artifacts.iter().enumerate() {
                let current = item.provides.get(&member);
                let prior = index.checked_sub(1).and_then(|i| artifacts[i].provides.get(&member));
                let change = match (prior, current) {
                    (None, None) => "absent",
                    (None, Some(_)) if index == 0 => "baseline",
                    (None, Some(_)) => "added",
                    (Some(_), None) => "removed",
                    (Some(before), Some(after)) if before.canonical != after.canonical => "breaking",
                    (Some(before), Some(after)) if before.version != after.version => "version changed",
                    _ => "unchanged",
                };
                let version = current.and_then(|m| m.version.as_deref());
                let kind = current.map(|m| &*m.kind);
                if !machine {
                    println!("| {} | {} | {} | {change} |", item.version.as_deref().unwrap_or("reference"),
                        version.unwrap_or("—"), kind.unwrap_or("—"));
                }
                history.push(json!({"package":item.version, "version":version, "kind":kind,
                    "shapeSha256":current.map(|m| &m.fingerprint), "change":change}));
            }
            json!({"owner":owner, "member":member, "history":history})
        }
        Command::Diff { before, after } => {
            let result = tools::diff(&tools::inspect(&before)?, &tools::inspect(&after)?)?;
            if !result.breaking.is_empty() { exit = 1; }
            if !machine {
                println!("{}  {}", result.owner, result.review);
                for (label, changes) in [("added", &result.added), ("breaking", &result.breaking),
                    ("version changed", &result.changed_versions), ("import changed", &result.changed_imports)] {
                    for id in changes { println!("  {label}  {id}"); }
                }
                if result.gate_changed { println!("  Gate generation changed. Restart required."); }
            }
            serde_json::to_value(result)?
        }
        Command::Migrate { input, frozen, gate } => {
            let result = tools::migrate(&input, frozen, gate)?;
            if !machine {
                eprintln!("Preview for {}. Gate {} → {}. No file was written.", result.id, result.frozen, result.proposed);
                if result.restart_required { eprintln!("Restart required. Generation 1 edits compose after generation 0."); }
                println!("{}", result.manifest);
            }
            serde_json::to_value(result)?
        }
    };
    if machine { out::print_json(&value); }
    Ok(exit)
}
