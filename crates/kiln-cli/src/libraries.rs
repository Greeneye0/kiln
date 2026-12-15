// SPDX-License-Identifier: MIT
//! Offline read-only library commands. Never look up a name on a registry or modify a profile.
use crate::out;
use anyhow::{Context, Result};
use kiln_manage::library_tools::{self as tools, Artifact};
use kiln_manage::manifest::RunSide;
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

pub fn run(args: Args, machine: bool) -> Result<i32> {
    let mut exit = 0;
    let value = match args.command {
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
                "shape":shape, "sha256":m.fingerprint, "scope":"static"});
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
