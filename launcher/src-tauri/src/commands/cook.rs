//! Tauri commands: cooking mods before the game starts (kiln_manage::cook; docs/kiln/launcher/app.md "Cooking mods").
//! A mod with a cook recipe has files that are made on this PC from this game (models, animations, sounds). `cook_plan`
//! says which mods of the game's profile need a cook now; `cook_run` cooks them (or one mod: "Cook again") as a task,
//! with each line the tools print as its progress. A mod whose cook fails is reported as not cooked: the others are
//! still cooked, and the game still starts.

use super::TaskId;
use super::app::{spawn_task, to_value};
use crate::state::{blocking, dirs};
use kiln_manage::Error;
use kiln_manage::cook::{self, CookJob, CookRun};
use kiln_manage::cooktools::Locate;
use tauri::{AppHandle, Manager};

/// The Python the Windows bundle carries (`<resources>/python/python.exe`, tools/launcher/build-windows.sh). None on
/// Linux and in a development build: the cook tools then run on the system's python3 (or `$KILN_PYTHON`).
pub(crate) fn bundled_python(app: &AppHandle) -> Option<std::path::PathBuf> {
    app.path().resolve("python/python.exe", tauri::path::BaseDirectory::Resource).ok().filter(|p| p.is_file())
}

/// The mods of the game's profile that have something to cook, each with whether it needs a cook now (`reason`:
/// never cooked for this game, the mod changed, the game was updated, its last cook failed, its cooked files are
/// gone) and how its last cook ended (`last`). Reads only: no tool is started.
#[tauri::command]
pub async fn cook_plan(game_id: String) -> Result<Vec<CookJob>, Error> {
    blocking(move || cook::plan(&crate::state::game(&game_id)?)).await
}

/// Cooks the mods of the game's profile that need it, or with `mod_id` that one mod whatever its record says ("Cook
/// again"), as one task (result: CookRun, one entry per mod cooked; kiln_manage::cook::cook_due). The active profile
/// is written again first when it changed since its activation (`activation` in the result), so Play cooks the mods
/// it then starts. Each due mod is cooked from nothing, every recipe: what made it due may be the game, which a
/// recipe's own check does not read. The game's lock is held meanwhile: no start of the game, no other cook of it.
/// Refused while the game runs, and right after any start of it (Play's cook and "Cook again" alike). A tool that hangs is stopped within the
/// launcher's limits, and the task's Cancel stops the tool that runs: either with every process it started. A mod's
/// failed cook is in the result with the tools' last lines, never an error of the task: the others are cooked, and
/// the caller starts the game all the same. When no tool can run (no Python, no zstd), every due mod is reported as
/// not cooked with the one sentence that says what to install.
#[tauri::command]
pub async fn cook_run(app: AppHandle, game_id: String, mod_id: Option<String>) -> Result<TaskId, Error> {
    let g = blocking({ let id = game_id.clone(); move || crate::state::game(&id) }).await?;
    let python = bundled_python(&app);
    let title = match &mod_id {
        Some(id) => format!("Cooking {id}"),
        None => "Cooking mods".to_string(),
    };
    Ok(spawn_task(&app, "cook_run", title, move |p| {
        cook::refuse_running(super::engines::game_running(&g)?)?;
        let dirs = dirs()?;
        // the tools: the copy this launcher carries, unpacked once under the data folder; never a checkout
        let locate = Locate::from_process(None, Some(dirs.root.join("cooktools")), python);
        // the task's progress takes the tools' lines, and its Cancel stops the tool that runs (with what it started)
        let p = std::cell::RefCell::new(p);
        // Play's cook is the start's first step (launch_begin): each mod's time is its own (start_progress)
        let play = mod_id.is_none();
        // Keep Play's task percentage monotonic and free of multi-mod tool line flicker across joined + follow-up cooks.
        let max_pct = std::cell::Cell::new(0.0_f32);
        let last_report: std::cell::RefCell<Option<(u32, String)>> = std::cell::RefCell::new(None);
        let report = |active: usize, done: usize, total: usize, failed: usize, job: &CookJob, line: Option<&str>, ended: bool| {
            if play {
                let key = kiln_manage::start_progress::cook_key(&job.id, &job.identity);
                super::launch::track(&g.id, |t| {
                    t.cook_parallel_event(super::launch::now_ms(), active, done, total, failed, &key, &job.name, line, ended)
                });
            }
            let pct = (done as f32 / total.max(1) as f32).clamp(0.0, 0.999).max(max_pct.get());
            max_pct.set(pct);
            let text = if active > 1 || ended {
                let shown_active = active.max(1);
                if active > 1 {
                    if failed > 0 {
                        format!("Cooking {shown_active} mods ({done} of {total} done, {failed} failed)")
                    } else {
                        format!("Cooking {shown_active} mods ({done} of {total} done)")
                    }
                } else {
                    format!("Cooking {} ({} of {total})", job.name, (done + 1).min(total))
                }
            } else {
                match line {
                    None => format!("Cooking {} ({} of {total})", job.name, (done + 1).min(total)),
                    Some(l) => format!("{}: {l}", job.name),
                }
            };
            let pct_key = (pct * 10_000.0).round() as u32;
            let mut prev = last_report.borrow_mut();
            if prev.as_ref().is_none_or(|(k, m)| *k != pct_key || m != &text) {
                *prev = Some((pct_key, text.clone()));
                drop(prev);
                p.borrow_mut().report(Some(pct), &text);
            }
        };
        let canceled = || p.borrow().canceled();
        // Play joins the background cook (and any pre-start ShroudForge pass running after the last cook): it waits
        // for the rest of it, then cooks what that left (kiln_manage::cook_ahead). No background round starts until
        // this task ends.
        let ahead = play.then(|| super::cook_ahead::ahead_of(&g.id));
        let joined = ahead.as_ref().map(|a| {
            a.join_with_prepass(
                &mut |i, n, job, line| {
                    let (running, done, total, failed) = a.progress_detail();
                    let active = running.len().max(1);
                    let total = total.max(n).max(done).max(i + 1);
                    report(active, done, total, failed, job, line, false);
                },
                &mut |ev| {
                    if play {
                        super::launch::track(&g.id, |t| {
                            t.prepass_event(super::launch::now_ms(), &ev.stage, &ev.mod_name, ev.current, ev.total)
                        });
                    }
                    let frac = if ev.total > 0 {
                        let pct = (ev.current.min(ev.total) as f32 / ev.total as f32).clamp(0.0, 0.999).max(max_pct.get());
                        max_pct.set(pct);
                        Some(pct)
                    } else {
                        let cur = max_pct.get();
                        (cur > 0.0).then_some(cur)
                    };
                    let kind = if ev.stage == "mod" && ev.total > 0 {
                        let name = kiln_manage::start_progress::clean_mod_name(&ev.mod_name);
                        kiln_manage::start_progress::DetailKind::ShroudForgePass {
                            mod_name: (!name.is_empty()).then_some(name),
                            current: ev.current.min(ev.total),
                            total: ev.total,
                        }
                    } else if ev.stage == "commit" {
                        kiln_manage::start_progress::DetailKind::ShroudForgeCommit
                    } else {
                        kiln_manage::start_progress::DetailKind::ShroudForgePreparing
                    };
                    let text = kiln_manage::start_progress::format_detail(&kind);
                    let pct_key = frac.map_or(u32::MAX, |f| (f * 10_000.0).round() as u32);
                    let mut prev = last_report.borrow_mut();
                    if prev.as_ref().is_none_or(|(k, m)| *k != pct_key || m != &text) {
                        *prev = Some((pct_key, text.clone()));
                        drop(prev);
                        p.borrow_mut().report(frac, &text);
                    }
                },
                &canceled,
            )
        });
        let before = joined.as_ref().map_or(&[][..], |j| &j.cooked);
        let waited = before.len();
        let waited_failed = before.iter().filter(|(m, _)| !m.ok).count();
        let run = cook::cook_due_after_events(&dirs, &g, mod_id.as_deref(), before, &locate,
            &mut |ev| match ev {
                cook::CookProgress::Start { total, active, done, failed, job, .. } => {
                    report(active, waited + done, waited + total, waited_failed + failed, job, None, false);
                }
                cook::CookProgress::Line { total, active, done, failed, job, line, .. } => {
                    report(active, waited + done, waited + total, waited_failed + failed, job, Some(line), false);
                }
                cook::CookProgress::End { total, active, done, failed, job, .. } => {
                    report(active, waited + done, waited + total, waited_failed + failed, job, None, true);
                }
            }, &canceled);
        if play {
            super::launch::track(&g.id, |t| t.cook_done(super::launch::now_ms()));
        }
        let run: CookRun = run?;
        // Play's next step: the game data Mod.OnBoot reads, once per game build (kiln_manage::boot_snapshot; well under a
        // second when it is there), only when an enabled mod of this start asks for the boot phase ("no mod needs the boot
        // snapshot" otherwise: nothing runs). Never an error and never longer than its limit: without it the game starts
        // all the same and kiln.boot says why (`bootSnapshot` in the result: shell/cook.ts says it in one line).
        let snapshot = play.then(|| boot_snapshot_step(&g, &kiln_manage::boot_snapshot::boot_mods(&g), &locate, &p));
        // A current OnBoot snapshot says nothing about the mods that just failed. Keep their result last.
        let failed = run.failed().count();
        if failed > 0 {
            let names = run.failed().take(5).map(|m| m.id.as_str()).collect::<Vec<_>>().join(", ");
            p.borrow_mut().report(Some(1.0), &format!("{} cooked, {failed} failed ({names})", run.mods.len() - failed));
        } else if !play && !run.mods.is_empty() {
            p.borrow_mut().report(Some(1.0), &format!("{} cooked", run.mods.len()));
        }
        let mut v = to_value(run)?;
        if let (Some(s), Some(o)) = (snapshot, v.as_object_mut()) {
            o.insert("bootSnapshot".into(), to_value(s)?);
        }
        Ok(v)
    }))
}

/// The boot game-data step of a start (kiln_manage::boot_snapshot): made, or found, when one of `mods` (the start's
/// enabled mods that ask for the boot phase) needs it; skipped without running anything otherwise. Its lines are the
/// task's progress, and the task's Cancel stops the tool. Never an error, never longer than its limit.
/// The start's own timeline follows it too (kiln_manage::start_progress, when Play began one: `launch_begin`): while the
/// tool checks, the time after the cook is not a stalled start; once it builds a snapshot, the start shows its
/// `boot-snapshot` step with the tool's lines, ended when the tool ends. A snapshot no mod needs, or one found current,
/// shows no step.
fn boot_snapshot_step(g: &kiln_manage::game::GameInstall, mods: &[String], locate: &Locate,
                      p: &std::cell::RefCell<&mut dyn kiln_manage::task::Progress>) -> kiln_manage::boot_snapshot::BootSnapshot {
    use kiln_manage::boot_snapshot as bs;
    use super::launch::{now_ms, track};
    let s = bs::make_if_needed(mods, || {
        track(&g.id, |t| t.boot_snapshot_check());
        let tools = kiln_manage::cooktools::locate(locate).map_err(|e| e.message);
        let s = bs::make_with(tools, &g.path, false, Some(bs::LAUNCHER_LIMIT), &mut |l| {
            track(&g.id, |t| t.boot_snapshot_line(now_ms(), l));
            p.borrow_mut().report(None, &format!("Game data for OnBoot mods ({}, once per game build): {l}", bs::SIZE_TEXT));
        }, &|| p.borrow().canceled());
        track(&g.id, |t| t.boot_snapshot_done(now_ms()));
        s
    });
    p.borrow_mut().report(Some(1.0), &s.summary());
    s
}

/// Play once with another profile (launch mode `once`): the same boot game-data step Play runs after its cook, for the
/// mods that single start loads (kiln_manage::boot_snapshot::boot_mods_once: the profile's enabled Kiln mods and, by
/// its rule, the Kiln drop-ins), before `launch_play` writes that profile's file. A task whose result is the
/// BootSnapshot (`skipped` when no mod of that start needs it). A single start cooks nothing. Refused while the game
/// runs; `not_found` for an unknown profile. A failed or missing producer is in the result, never the task's error:
/// the start goes on and kiln.boot says why the game data is unavailable.
#[tauri::command]
pub async fn boot_snapshot_run(app: AppHandle, game_id: String, profile_id: String) -> Result<TaskId, Error> {
    let g = blocking({ let id = game_id.clone(); move || crate::state::game(&id) }).await?;
    let python = bundled_python(&app);
    Ok(spawn_task(&app, "boot_snapshot_run", "Game data for OnBoot mods".to_string(), move |p| {
        cook::refuse_running(super::engines::game_running(&g)?)?;
        let dirs = dirs()?;
        let mods = kiln_manage::boot_snapshot::boot_mods_once(&dirs, &g, &profile_id)?;
        let locate = Locate::from_process(None, Some(dirs.root.join("cooktools")), python);
        let p = std::cell::RefCell::new(p);
        to_value(boot_snapshot_step(&g, &mods, &locate, &p))
    }))
}
