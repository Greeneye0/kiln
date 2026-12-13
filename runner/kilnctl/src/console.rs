// SPDX-License-Identifier: MIT
//! `kilnctl cmd`: runs a command line on a running server through Kiln's console folder
//! (`kiln/control/console/<name>.cmd` -> `<name>.result.json`, handled by Kiln.Chat on the tick thread).
//! The exchange itself is kiln_manage::control.
use crate::config;
use crate::util::Km;
use anyhow::{Context, Result, bail};
use std::path::{Path, PathBuf};
use std::time::Duration;

pub struct CmdArgs {
    pub target: String,
    pub line: String,
    pub source: Option<String>,
    pub complete: bool,
    pub json: bool,
    pub timeout: Duration,
}

/// The server folder: an instance name, or a path to a server folder.
fn server_dir(target: &str) -> Result<PathBuf> {
    let p = Path::new(target);
    if (target.contains('/') || target.starts_with('.')) && p.is_dir() {
        return Ok(p.to_path_buf());
    }
    Ok(config::load(target)?.dir)
}

pub fn run(a: CmdArgs) -> Result<i32> {
    let dir = server_dir(&a.target)?;
    let kiln = dir.join("kiln");
    if !kiln.is_dir() {
        bail!("{} has no kiln/ folder (deploy Kiln first)", dir.display());
    }
    let text = kiln_manage::control::console_text(&a.line, a.source.as_deref(), a.complete).km()?;
    let raw = match kiln_manage::control::console(&dir, &text, a.timeout) {
        Ok(raw) => raw,
        Err(e) if e.code == kiln_manage::ErrorCode::Timeout => {
            let picked = e
                .detail
                .as_ref()
                .and_then(|d| d["picked"].as_bool())
                .unwrap_or(false);
            eprintln!(
                "kilnctl: no answer within {} s{} (is the server running with Kiln, Kiln.Chat and at least one mod loaded?)",
                a.timeout.as_secs(),
                if picked {
                    " although the file was picked up"
                } else {
                    ""
                }
            );
            return Ok(2);
        }
        Err(e) => return Err(anyhow::Error::msg(e.message)),
    };
    if a.json {
        println!("{}", raw.trim_end());
    }
    let doc: serde_json::Value = serde_json::from_str(&raw).context("the result is not JSON")?;
    let status = exit_status(&doc);
    if !a.json {
        for r in doc
            .get("results")
            .and_then(|v| v.as_array())
            .into_iter()
            .flatten()
        {
            for o in r
                .get("output")
                .and_then(|v| v.as_array())
                .into_iter()
                .flatten()
            {
                println!("{}", o.as_str().unwrap_or_default());
            }
            if let Some(c) = r.get("completions").and_then(|v| v.as_array()) {
                for s in c {
                    println!("{}", s.as_str().unwrap_or_default());
                }
            }
            if let Some(e) = r.get("error").and_then(|v| v.as_str()) {
                eprintln!("error: {e}");
            }
        }
        if status == 2 {
            eprintln!(
                "kilnctl: a command is still running. Check the server log for its outcome before retrying."
            );
        }
    }
    Ok(status)
}

fn exit_status(doc: &serde_json::Value) -> i32 {
    // The folder can return a provisional ok before an asynchronous command finishes.
    if doc.get("ok").and_then(|v| v.as_bool()) != Some(true) {
        return 1;
    }
    if doc["results"]
        .as_array()
        .is_some_and(|rows| rows.iter().any(|row| row["running"] == true))
    {
        return 2;
    }
    0
}

#[cfg(test)]
mod tests {
    use super::exit_status;
    use serde_json::json;

    #[test]
    fn pending_is_not_a_final_success() {
        let mut doc = json!({"ok": true, "results": [{"ok":true}, {"ok":true, "running":true}]});
        assert_eq!(exit_status(&doc), 2);
        doc["results"][1]["running"] = json!(false);
        assert_eq!(exit_status(&doc), 0);
    }

    #[test]
    fn failed_lines_take_precedence_over_waiting() {
        let doc = json!({"ok":false, "results":[{"ok":false}, {"running":true}]});
        assert_eq!(exit_status(&doc), 1);
        assert_eq!(exit_status(&json!({})), 1);
    }
}
