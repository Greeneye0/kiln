// SPDX-License-Identifier: MIT
//! `kiln logs`: kiln/logs/kiln.log of a server or game, filtered by mod and level; --follow keeps reading.

use crate::out::CliError;
use crate::project::Project;
use crate::server;
use anyhow::Result;
use serde_json::json;
use std::time::Duration;

#[derive(clap::Args)]
pub struct LogsArgs {
    #[arg(long)]
    pub server: Option<String>,
    /// Keep printing new lines (Ctrl-C to stop).
    #[arg(long, short = 'f')]
    pub follow: bool,
    /// Only this mod's lines (`[mod:<id>]`, its native mod and service lines that name it).
    #[arg(long = "mod", value_name = "ID")]
    pub mod_id: Option<String>,
    /// Lowest level: D, I, W or E.
    #[arg(long, value_name = "LEVEL")]
    pub level: Option<String>,
    /// How many of the last lines to start with.
    #[arg(long, short = 'n', default_value_t = 50)]
    pub lines: usize,
    /// Another log of the folder: kiln.log (default), game, proxy, mods.txt.
    #[arg(long, default_value = "kiln")]
    pub file: String,
}

fn rank(c: char) -> u8 {
    match c {
        'D' => 0,
        'I' => 1,
        'W' => 2,
        'E' => 3,
        _ => 1,
    }
}

pub fn run(a: LogsArgs, json: bool) -> Result<i32> {
    let project = Project::find(None).ok();
    let srv = server::resolve(a.server.as_deref(), project.as_ref())?;
    let path = match a.file.as_str() {
        "kiln" | "kiln.log" => srv.dir.join("kiln/logs/kiln.log"),
        "proxy" | "proxy.log" => srv.dir.join("kiln/logs/proxy.log"),
        "mods" | "mods.txt" => srv.dir.join("kiln/logs/mods.txt"),
        "game" => srv.dir.join("logs/enshrouded_server.log"),
        other => srv.dir.join(other),
    };
    if !path.is_file() && !a.follow {
        return Err(CliError::new("not_found", format!("{} does not exist yet", path.display())).into());
    }
    let min = a.level.as_deref().and_then(|l| l.chars().next()).map(|c| rank(c.to_ascii_uppercase())).unwrap_or(0);
    let tag = a.mod_id.as_ref().map(|id| format!("mod:{id}"));
    let keep = |line: &str| -> Option<serde_json::Value> {
        match kiln_manage::logs::parse_line(line) {
            Some(l) => {
                if rank(l.level) < min {
                    return None;
                }
                if let (Some(t), Some(id)) = (&tag, &a.mod_id) {
                    let mine = &l.source == t || l.source == format!("native:{id}") || l.message.contains(&format!("mod {id} "));
                    if !mine {
                        return None;
                    }
                }
                Some(json!({"t": l.time, "level": l.level.to_string(), "tag": l.source, "text": l.message}))
            }
            None if tag.is_none() && min == 0 => Some(json!({"t": null, "level": null, "tag": null, "text": line})),
            None => None,
        }
    };
    let emit = |line: &str| {
        if let Some(v) = keep(line) {
            if json {
                println!("{v}");
            } else {
                println!("{line}");
            }
        }
    };
    let bytes = std::fs::read(&path).unwrap_or_default();
    // following: the complete lines, then the follower from there (see `follow_from`)
    let end = if a.follow { follow_from(&bytes) } else { bytes.len() };
    let text = String::from_utf8_lossy(&bytes[..end]).replace('\r', "");
    let all: Vec<&str> = text.lines().filter(|l| keep(l).is_some()).collect();
    for l in &all[all.len().saturating_sub(a.lines)..] {
        emit(l);
    }
    if !a.follow {
        return Ok(0);
    }
    let mut f = kiln_manage::logs::Follower::open_at(&path, end as u64)?;
    loop {
        for l in f.poll()? {
            emit(&l);
        }
        std::thread::sleep(Duration::from_millis(250));
    }
}

/// Where a follower goes on from a first read of a log: after its last line break. What was written after the read is
/// not missed (a follower opened at the file's end then skipped it), and a last line still being written is shown once,
/// whole, by the follower when it is finished, not half now and its rest as a line of its own.
fn follow_from(bytes: &[u8]) -> usize {
    bytes.iter().rposition(|b| *b == b'\n').map_or(0, |i| i + 1)
}

/// `kiln debug --client <install> --observe`: a client's kiln.log as it grows (its last `lines` first; Kiln's
/// counters and a counter sample's lines are log lines) and, between reads, whatever `tick` reports (the session mode).
/// Read only: no debugger is involved and nothing can pause the game. `rounds`: how many reads (None: until stopped).
pub fn observe(path: &std::path::Path, lines: usize, json: bool, out: &mut dyn std::io::Write, tick: &mut dyn FnMut() -> Option<String>, rounds: Option<usize>) -> Result<()> {
    let show = |out: &mut dyn std::io::Write, line: &str| -> std::io::Result<()> {
        if json {
            let v = match kiln_manage::logs::parse_line(line) {
                Some(l) => json!({"t": l.time, "level": l.level.to_string(), "tag": l.source, "text": l.message}),
                None => json!({"t": null, "level": null, "tag": null, "text": line}),
            };
            writeln!(out, "{v}")
        } else {
            writeln!(out, "{line}")
        }
    };
    if let Some(t) = tick() {
        writeln!(out, "{t}")?;
    }
    let bytes = std::fs::read(path).unwrap_or_default();
    let end = follow_from(&bytes);
    let text = String::from_utf8_lossy(&bytes[..end]).replace('\r', "");
    let all: Vec<&str> = text.lines().collect();
    for l in &all[all.len().saturating_sub(lines)..] {
        show(out, l)?;
    }
    out.flush()?;
    let mut f = kiln_manage::logs::Follower::open_at(path, end as u64)?;
    let mut n = 0;
    while rounds.is_none_or(|r| n < r) {
        for l in f.poll()? {
            show(out, &l)?;
        }
        if let Some(t) = tick() {
            writeln!(out, "{t}")?;
        }
        out.flush()?;
        n += 1;
        if rounds.is_none_or(|r| n < r) {
            std::thread::sleep(Duration::from_millis(250));
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    /// A last line still being written when observing starts is shown once, whole, when it is finished (it was shown
    /// half, and its rest as a line of its own); the follower goes on from where the first read stopped, so nothing
    /// written between that read and the follower is missed either.
    #[test]
    fn observing_shows_a_line_being_written_once_whole() {
        let dir = std::env::temp_dir().join(format!("kiln-observe-partial-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let log = dir.join("kiln.log");
        std::fs::write(&log, "first\nsecond\nthird, being writ").unwrap();
        let mut ticks = 0;
        let mut tick = || {
            ticks += 1;
            if ticks == 2 {
                use std::io::Write;
                std::fs::OpenOptions::new().append(true).open(&log).unwrap().write_all(b"ten\nfourth\n").unwrap();
            }
            None
        };
        let mut out = Vec::new();
        super::observe(&log, 20, false, &mut out, &mut tick, Some(2)).unwrap();
        assert_eq!(String::from_utf8(out).unwrap(), "first\nsecond\nthird, being written\nfourth\n");
        let _ = std::fs::remove_dir_all(&dir);
    }
}
