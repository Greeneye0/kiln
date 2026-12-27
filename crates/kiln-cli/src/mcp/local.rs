// SPDX-License-Identifier: MIT
//! The project tools of `kiln mcp` (stdio only): thin wrappers that run this `kiln` again with `--json` and the
//! arguments as argv (no shell), each with a time limit, and return its JSON. They act only on the paths given or the
//! project's own settings; none starts the game client or touches a save. `kiln_status` reads what is installed.

use serde_json::{Value, json};
use std::path::PathBuf;
use std::time::Duration;

/// stdout kept from one command.
const MAX_OUT: usize = 96 * 1024;
const MAX_ERR: usize = 6 * 1024;

fn s<'a>(a: &'a Value, k: &str) -> Option<&'a str> {
    a.get(k).and_then(Value::as_str).filter(|x| !x.is_empty())
}

/// A value passed as an argument: never an option (`-x`), never with a NUL or a newline.
fn arg(a: &Value, k: &str) -> Result<Option<String>, String> {
    match s(a, k) {
        None => Ok(None),
        Some(v) if v.starts_with('-') => Err(format!("`{k}` may not start with '-'")),
        Some(v) if v.contains(['\0', '\n', '\r']) || v.len() > 4096 => Err(format!("`{k}` is not a value kiln takes")),
        Some(v) => Ok(Some(v.to_string())),
    }
}

fn list(a: &Value, k: &str) -> Result<Vec<String>, String> {
    let mut v = vec![];
    for x in a.get(k).and_then(Value::as_array).into_iter().flatten() {
        let Some(t) = x.as_str() else { return Err(format!("`{k}` holds strings")) };
        if t.starts_with('-') || t.contains(['\0', '\n', '\r']) {
            return Err(format!("`{k}`: {t:?} is not a value kiln takes"));
        }
        v.push(t.to_string());
    }
    Ok(v)
}

/// The argv (after `kiln --json`) and the time limit of a project tool.
pub fn command(tool: &str, a: &Value) -> Result<(Vec<String>, Duration), String> {
    let mut v: Vec<String> = vec![];
    let push_opt = |v: &mut Vec<String>, flag: &str, val: Option<String>| {
        if let Some(x) = val {
            v.push(flag.to_string());
            v.push(x);
        }
    };
    let min = |m: u64| Duration::from_secs(m * 60);
    let t = match tool {
        "kiln_new" => {
            v.push("new".into());
            if a.get("list").and_then(Value::as_bool).unwrap_or(false) {
                v.push("--list".into());
            } else {
                let template = arg(a, "template")?.ok_or("`template` is required (or `list: true`)")?;
                let name = arg(a, "name")?.ok_or("`name` is required")?;
                v.push(template);
                v.push(name);
                push_opt(&mut v, "--dir", arg(a, "dir")?);
                push_opt(&mut v, "--server", arg(a, "server")?);
                for x in list(a, "set")? {
                    v.push("--set".into());
                    v.push(x);
                }
            }
            min(5)
        }
        "kiln_build" => {
            v.push("build".into());
            if let Some(p) = arg(a, "project")? {
                v.push(p);
            }
            push_opt(&mut v, "--configuration", arg(a, "configuration")?);
            if a.get("no_cook").and_then(Value::as_bool).unwrap_or(false) {
                v.push("--no-cook".into());
            }
            min(10)
        }
        "kiln_lint" => {
            v.push("lint".into());
            push_opt(&mut v, "--min-severity", arg(a, "min_severity")?);
            for x in list(a, "off")? {
                v.push("--off".into());
                v.push(x);
            }
            v.extend(list(a, "paths")?);
            min(2)
        }
        "kiln_test" => {
            v.push("test".into());
            let secs = a.get("timeout").and_then(Value::as_u64).unwrap_or(300).clamp(5, 1800);
            if let Some(m) = arg(a, "mod")? {
                v.push(m);
            }
            if let Some(f) = arg(a, "filter")? {
                if v.len() == 1 {
                    return Err("`filter` needs `mod`".into());
                }
                v.push(f);
            }
            push_opt(&mut v, "--exact", arg(a, "exact")?);
            push_opt(&mut v, "--server", arg(a, "server")?);
            v.push("--timeout".into());
            v.push(secs.to_string());
            Duration::from_secs(secs + 30)
        }
        "kiln_deploy" => {
            v.push("deploy".into());
            if let Some(p) = arg(a, "project")? {
                v.push(p);
            }
            push_opt(&mut v, "--server", arg(a, "server")?);
            push_opt(&mut v, "--configuration", arg(a, "configuration")?);
            if a.get("reload").and_then(Value::as_bool).unwrap_or(true) {
                v.push("--reload".into());
            }
            min(10)
        }
        "kiln_reload" => {
            v.push("reload".into());
            if let Some(m) = arg(a, "mod")? {
                v.push(m);
            }
            push_opt(&mut v, "--server", arg(a, "server")?);
            min(2)
        }
        "kiln_refresh_metadata" => {
            if a.as_object().is_some_and(|o| o.keys().any(|k| !matches!(k.as_str(), "mod" | "all" | "server"))) {
                return Err("expected `mod` or `all: true` and an optional `server`".into());
            }
            v.push("refresh-metadata".into());
            match (a.get("mod"), a.get("all")) {
                (Some(Value::String(_)), None) => {
                    let id = arg(a, "mod")?.ok_or("give a nonempty mod id")?;
                    v.push(crate::control::metadata_id(&id)?);
                }
                (None, Some(Value::Bool(true))) => v.push("--all".into()),
                _ => return Err("give exactly one of `mod` or `all: true`".into()),
            }
            if a.get("server").is_some() {
                let server = arg(a, "server")?.ok_or("give a nonempty server name or folder")?;
                push_opt(&mut v, "--server", Some(server));
            }
            min(2)
        }
        "kiln_logs" => {
            v.push("logs".into());
            push_opt(&mut v, "--server", arg(a, "server")?);
            push_opt(&mut v, "--mod", arg(a, "mod")?);
            push_opt(&mut v, "--level", arg(a, "level")?);
            push_opt(&mut v, "--file", arg(a, "file")?.map(|f| match f.as_str() { "kiln" | "proxy" | "mods" | "game" => Ok(f), _ => Err("`file`: kiln, proxy, mods or game") }).transpose()?);
            let n = a.get("lines").and_then(Value::as_u64).unwrap_or(100).clamp(1, 2000);
            v.push("--lines".into());
            v.push(n.to_string());
            min(1)
        }
        "kiln_blocks" => {
            v.push("blocks".into());
            match arg(a, "show")? {
                Some(name) => {
                    v.push("show".into());
                    v.push(name);
                    if a.get("programs").and_then(Value::as_bool).unwrap_or(false) {
                        v.push("--programs".into());
                    }
                }
                None => {
                    v.push("list".into());
                    push_opt(&mut v, "--mod", arg(a, "mod")?);
                }
            }
            push_opt(&mut v, "--server", arg(a, "server")?);
            min(1)
        }
        "kiln_catalog_query" => {
            v.push("catalog".into());
            v.push("search".into());
            v.push(arg(a, "query")?.ok_or("`query` is required")?);
            push_opt(&mut v, "--section", arg(a, "section")?);
            push_opt(&mut v, "--side", arg(a, "side")?);
            let n = a.get("limit").and_then(Value::as_u64).unwrap_or(20).clamp(1, 200);
            v.push("--limit".into());
            v.push(n.to_string());
            min(1)
        }
        _ => return Err(format!("no project tool {tool}")),
    };
    Ok((v, t))
}

fn tail(s: &str, max: usize) -> String {
    if s.len() <= max {
        return s.to_string();
    }
    let mut i = s.len() - max;
    while !s.is_char_boundary(i) {
        i += 1;
    }
    format!("...{}", &s[i..])
}

fn head(s: &str, max: usize) -> String {
    if s.len() <= max {
        return s.to_string();
    }
    let mut i = max;
    while !s.is_char_boundary(i) {
        i -= 1;
    }
    format!("{}\n... (cut at {} KiB)", &s[..i], max / 1024)
}

/// Runs a project tool: (text, is_error).
pub async fn run(tool: &str, a: &Value) -> (String, bool) {
    if tool == "kiln_status" {
        return (status_text(), false);
    }
    let (argv, limit) = match command(tool, a) {
        Ok(x) => x,
        Err(e) => return (e, true),
    };
    let exe = match std::env::current_exe() {
        Ok(e) => e,
        Err(e) => return (format!("cannot find this kiln to run: {e}"), true),
    };
    let mut cmd = tokio::process::Command::new(exe);
    cmd.arg("--json").args(&argv).stdin(std::process::Stdio::null()).stdout(std::process::Stdio::piped()).stderr(std::process::Stdio::piped()).kill_on_drop(true);
    let child = match cmd.spawn() {
        Ok(c) => c,
        Err(e) => return (format!("kiln {}: {e}", argv.join(" ")), true),
    };
    let out = match tokio::time::timeout(limit, child.wait_with_output()).await {
        Ok(Ok(o)) => o,
        Ok(Err(e)) => return (format!("kiln {}: {e}", argv.join(" ")), true),
        Err(_) => return (format!("kiln {} took longer than {} s and was stopped", argv.join(" "), limit.as_secs()), true),
    };
    let code = out.status.code().unwrap_or(-1);
    let mut stdout = String::from_utf8_lossy(&out.stdout).into_owned();
    if tool == "kiln_logs"
        && let Some(g) = s(a, "grep")
    {
        stdout = stdout.lines().filter(|l| l.contains(g)).collect::<Vec<_>>().join("\n");
    }
    let stderr = String::from_utf8_lossy(&out.stderr);
    let mut text = format!("kiln {} -> exit {code}\n", argv.join(" "));
    if !stdout.trim().is_empty() {
        text.push_str(&head(stdout.trim_end(), MAX_OUT));
        text.push('\n');
    }
    if !stderr.trim().is_empty() && (code != 0 || stdout.trim().is_empty()) {
        text.push_str("stderr (end):\n");
        text.push_str(&tail(stderr.trim_end(), MAX_ERR));
    }
    (text, code != 0)
}

/// kiln_status: this kiln, its SDK, the data folder, the games, the server instances and labs.
pub fn status() -> Value {
    let dirs = kiln_manage::paths::DataDirs::locate().ok();
    let games: Vec<Value> = kiln_manage::game::detect().unwrap_or_default().into_iter().map(|g| json!({
        "kind": format!("{:?}", g.kind).to_lowercase(), "path": g.path, "platform": format!("{:?}", g.platform).to_lowercase(), "build": g.build_id,
        "kiln": g.path.join("kiln").is_dir(),
    })).collect();
    let instances: Vec<Value> = kiln_manage::server::instance::list().unwrap_or_default().into_iter().map(|i| json!({
        "id": i.id, "name": i.name, "dir": i.dir, "port": i.port, "remote": i.remote.is_some(),
    })).collect();
    let labs_dir = std::env::var_os("KILN_LABS").map(PathBuf::from).unwrap_or_else(|| kiln_manage::util::home().join("srv/enshrouded/labs"));
    let mut labs: Vec<String> = std::fs::read_dir(&labs_dir).into_iter().flatten().flatten()
        .filter(|e| e.path().is_dir() && labs_dir.join(format!("{}.pfx", e.file_name().to_string_lossy())).is_dir())
        .map(|e| e.file_name().to_string_lossy().into_owned()).collect();
    labs.sort();
    json!({
        "kiln": kiln_manage::version(),
        "sdk": crate::tools::sdk_version(),
        "exe": std::env::current_exe().ok(),
        "dataFolder": dirs.as_ref().map(|d| &d.root),
        "server": std::env::var("KILN_SERVER").ok(),
        "games": games,
        "serverInstances": instances,
        "labs": {"folder": labs_dir, "names": labs},
        "repo": crate::tools::repo(),
    })
}

fn status_text() -> String {
    let v = status();
    format!("{}\n(kiln_status reads what is installed; it changes nothing.)", serde_json::to_string_pretty(&v).unwrap_or_default())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn refresh_metadata_requires_an_explicit_target() {
        let args = |a| command("kiln_refresh_metadata", &a).map(|(argv, _)| argv);
        assert_eq!(args(json!({"mod":"my.pack", "server":"lab1"})).unwrap(), ["refresh-metadata", "my.pack", "--server", "lab1"]);
        assert_eq!(args(json!({"all":true})).unwrap(), ["refresh-metadata", "--all"]);
        for invalid in [
            json!({}), json!({"mod":""}), json!({"mod":42}), json!({"mod":"--all"}),
            json!({"mod":"a b"}), json!({"mod":"x\nreload y"}), json!({"all":true,"mod":"a"}),
            json!({"all":true,"mod":null}), json!({"all":false}), json!({"all":"true"}),
            json!({"all":true,"server":false}), json!({"mod":"a","server":""}),
            json!({"all":true,"id":"a"}), json!({"mod":"a","servers":"other"}), json!({"mod":"x".repeat(4097)}),
        ] {
            assert!(args(invalid.clone()).is_err(), "{invalid}");
        }
    }

    #[test]
    fn argv_never_takes_an_option_from_a_value() {
        assert!(command("kiln_build", &json!({"project": "--help"})).is_err());
        assert!(command("kiln_lint", &json!({"paths": ["a", "-rf"]})).is_err());
        let (v, _) = command("kiln_deploy", &json!({"project": "M.csproj", "server": "lab1"})).unwrap();
        assert_eq!(v, ["deploy", "M.csproj", "--server", "lab1", "--reload"]);
        let (v, _) = command("kiln_deploy", &json!({"reload": false})).unwrap();
        assert_eq!(v, ["deploy"]);
        let (v, t) = command("kiln_test", &json!({"mod": "m", "timeout": 60})).unwrap();
        assert_eq!(v, ["test", "m", "--timeout", "60"]);
        assert_eq!(t.as_secs(), 90);
        let (v, _) = command("kiln_logs", &json!({"mod": "m", "lines": 5000})).unwrap();
        assert_eq!(v, ["logs", "--mod", "m", "--lines", "2000"]);
        assert!(command("kiln_logs", &json!({"file": "/etc/passwd"})).is_err());
        let (v, _) = command("kiln_new", &json!({"list": true})).unwrap();
        assert_eq!(v, ["new", "--list"]);
        let (v, _) = command("kiln_catalog_query", &json!({"query": "Wood Log", "limit": 3})).unwrap();
        assert_eq!(v, ["catalog", "search", "Wood Log", "--limit", "3"]);
        assert!(command("kiln_run", &json!({})).is_err());
    }
}
