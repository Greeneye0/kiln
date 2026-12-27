// SPDX-License-Identifier: MIT
//! `kilnctl cook`: the cook of the mods a game's profile loads (`kiln_manage::cook`), as the launcher's Cook does it.
//! A mod with a recipe (`*/cook.json`) is cooked on each machine from that machine's game files, so a mod imported with
//! `kilnctl library import` and switched on with `kilnctl profile add` has no cooked assets until this has run: the
//! game logs each missing file as "no cooked". The tools are Python, this machine's ([`kiln_manage::cooktools`]
//! unpacks the copy this build carries); nothing is ever compiled here.
use crate::bundle::data_dirs;
use crate::client::client_at;
use crate::util::Km;
use anyhow::Result;
use kiln_manage::cook;
use kiln_manage::cooktools::Locate;
use kiln_manage::game::{GameInstall, GameKind};
use std::path::{Path, PathBuf};

/// The client a `--check` reads: the folder given, else the one Steam knows. Reads only, so the real folder needs no
/// `--real` (as `client status`).
fn client_read(dir: Option<&Path>) -> Result<GameInstall> {
    Ok(match dir {
        Some(d) => kiln_manage::game::inspect(d).km()?,
        None => kiln_manage::game::detect().km()?.into_iter().find(|g| g.kind == GameKind::Client)
            .ok_or_else(|| anyhow::anyhow!("no Enshrouded client in any Steam library (pass --dir)"))?,
    })
}

/// The Kiln repository: `$KILN_REPO`, else the checkout this kilnctl was built from, as `kiln`'s `tools::repo`. A
/// build carrying the tools needs none; one without them cooks only with a checkout, and a checkout also brings
/// soundcook's native helper (`.out/soundcook`), which a `cargo build` does not embed.
fn repo() -> Option<PathBuf> {
    if let Some(r) = std::env::var_os("KILN_REPO").filter(|v| !v.is_empty()) {
        return Some(kiln_manage::winpath::plain(PathBuf::from(r)));
    }
    const TREE: &str = match option_env!("KILN_RELEASE_BUILD") {
        Some(_) => "",
        None => env!("CARGO_MANIFEST_DIR"),
    };
    if TREE.is_empty() {
        return None;
    }
    let built = Path::new(TREE).join("../..");
    built.join("managed/Kiln.Sdk/Sdk/Sdk.props").is_file()
        .then(|| kiln_manage::winpath::plain(built.canonicalize().unwrap_or(built)))
}

/// What a cook would do and why each mod is due ([`cook::plan`]): no tool is started and nothing is written. Exit 1
/// when any mod needs a cook, so a script can ask before it starts the game.
pub fn check(dir: Option<PathBuf>) -> Result<i32> {
    let g = client_read(dir.as_deref())?;
    let jobs = cook::plan(&g).km()?;
    if jobs.is_empty() {
        println!("no mod of this game's profile has a recipe to cook");
        return Ok(0);
    }
    let mut due = 0;
    for j in &jobs {
        match j.reason {
            Some(r) => {
                due += 1;
                println!("cook      {} ({}): {}", j.name, j.id, r.text());
            }
            None => println!("cooked    {} ({})", j.name, j.id),
        }
    }
    println!("{due} of {} mod(s) with a recipe need a cook", jobs.len());
    Ok(if due == 0 { 0 } else { 1 })
}

/// Cooks the mods of the game's profile that are due, or with `only` that one whatever its record says (the launcher's
/// "Cook again"). The tools' lines are printed as they come. A mod whose cook failed is reported with what the tools
/// last said and never stops the others, so the exit code is 1 while every other mod was cooked. Refused while the
/// game runs: a cook writes the files the game is using.
pub fn run(dir: Option<PathBuf>, only: Option<String>, real: bool) -> Result<i32> {
    let dirs = data_dirs()?;
    let g = client_at(dir.as_deref(), real)?;
    cook::refuse_running(kiln_manage::game::status(&dirs, &g).km()?.running).km()?;
    // the tools: the copy this build carries, unpacked once under the data folder; this machine's Python runs them
    let locate = Locate::from_process(repo(), Some(dirs.root.join("cooktools")), None);
    let report = &mut |i: usize, n: usize, job: &cook::CookJob, line: Option<&str>| match line {
        None => println!("cooking   {} of {n}: {} ({})", i + 1, job.name, job.reason.map_or("you asked", |r| r.text())),
        Some(l) => println!("  {l}"),
    };
    let r = cook::cook_due(&dirs, &g, only.as_deref(), &locate, report, &|| false).km()?;
    if let Some(a) = &r.activation {
        println!("profile   {} written again first (generation {})", a.profile_id, a.generation);
    }
    if r.mods.is_empty() {
        println!("nothing was due");
        return Ok(0);
    }
    for m in &r.mods {
        if m.ok {
            println!("cooked    {} ({}), {}", m.name, m.id, m.reason.text());
        } else {
            println!("failed    {} ({}): {}", m.name, m.id, m.error.as_deref().unwrap_or("no reason given"));
        }
    }
    Ok(if r.failed().next().is_none() { 0 } else { 1 })
}
