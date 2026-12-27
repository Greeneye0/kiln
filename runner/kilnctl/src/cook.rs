// SPDX-License-Identifier: MIT
//! `kilnctl cook`: the cook of the mods a game's profile loads (`kiln_manage::cook`), as the launcher's Cook does it.
//! A release unpacks its own tools on first use. Python comes from this machine.
use crate::bundle::data_dirs;
use crate::client::client_at;
use crate::util::Km;
use anyhow::Result;
use kiln_manage::cook;
use kiln_manage::cooktools::Locate;
use std::path::{Path, PathBuf};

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

/// What a cook would do and why each mod is due ([`cook::plan`]): no tool is started and no mod or profile is changed. Exit 1
/// when any mod needs a cook, so a script can ask before it starts the game.
pub fn check(dir: Option<PathBuf>) -> Result<i32> {
    // As for client status, a read is safe in the real Steam folder. Still require a client.
    let g = client_at(dir.as_deref(), true)?;
    let jobs = cook::plan(&g).km()?;
    if jobs.is_empty() {
        println!("no enabled mod to cook in the active profile");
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
    println!("due for a cook: {due} of {}", jobs.len());
    Ok(if due == 0 { 0 } else { 1 })
}

/// Cooks the mods of the game's profile that are due, or with `only` that one whatever its record says (the launcher's
/// "Cook again"). The tools' lines are printed as they come. A mod whose cook failed is reported with what the tools
/// last said and never stops the others, so the exit code is 1 while every other mod was cooked. Refused while the
/// game runs: a cook writes the files the game is using.
pub fn run(dir: Option<PathBuf>, only: Option<String>, real: bool) -> Result<i32> {
    let dirs = data_dirs()?;
    let mut g = client_at(dir.as_deref(), real)?;
    // Refuse before asking a background cook to stop or creating the game's lock file.
    cook::refuse_running(kiln_manage::proc::find_game(&g).km()?.is_some()).km()?;
    #[cfg(target_os = "macos")]
    eprintln!("kilnctl: close the game before cooking. Kiln cannot detect a running game on macOS.");
    // Only a cook launches workers. Other commands, including server startup, need no helper lookup.
    if let Ok(exe) = std::env::current_exe() {
        kiln_manage::cookclips::set_helper(exe);
    }
    // the tools: the copy this build carries, unpacked once under the data folder; this machine's Python runs them
    let locate = Locate::from_process(repo(), Some(dirs.root.join("cooktools")), None);
    let report = &mut |i: usize, n: usize, job: &cook::CookJob, line: Option<&str>| match line {
        None => println!("cooking   {} of {n}: {} ({})", i + 1, job.name, job.reason.map_or("you asked", |r| r.text())),
        Some(l) => println!("  {l}"),
    };
    // Another process can take longer than cook_due's ten-second lock wait. As in the launcher,
    // wait for its turn, then plan again under the lock. cook_due checks for a running game on both sides.
    let mut told = false;
    let mut waiting = || {
        if !told {
            eprintln!("kilnctl: waiting for another cook or game operation to finish");
            told = true;
        }
    };
    kiln_manage::cook_turn::free(&g.path, &mut waiting, &|| false).km()?;
    let r = kiln_manage::cook_turn::past_busy(
        &mut || {
            // Steam may have updated the game during a long wait.
            if let Some(build) = kiln_manage::game::steam_build_now(&g) {
                g.build_id = Some(build);
            }
            cook::cook_due(&dirs, &g, only.as_deref(), &locate, report, &|| false)
        },
        &mut waiting, &|| false, &|| false,
    ).km()?;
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
