//! (0.2.0-dev.32.36) A local server's status as the AI assistants' tools give it. A running server's capability report
//! (kiln/state/capabilities.json) holds one row per capability, about 870 on a 32.35 Steam server (over 200 KiB): a
//! server task's result (`task_get` of `server_start`, `server_stop`, `server_restart`) carries [`server`], a summary
//! with the rows' counts only, and `server_status` the whole status with the counts ([`with_capabilities`]); its
//! `capabilities` argument adds the rows, all or one kind of them ([`Rows`]).

use kiln_manage::Error;
use serde_json::{Map, Value, json};

/// Where the capability rows are, for an answer that gives only their counts.
pub const ROWS_HINT: &str =
    "server_status with \"capabilities\": true lists every capability row; \"not_ok\", \"missing\", \"failed\" or \"pending\" only those.";

/// Which capability rows `server_status` lists (its `capabilities` argument).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Rows {
    /// None: the counts only (the default).
    None,
    All,
    /// Every row except available with reason none, including reserved and contradictory rows.
    NotOk,
    Missing,
    Failed,
    Pending,
}

impl Rows {
    /// The `capabilities` argument: true / "all", false / absent, or one kind.
    pub fn from_arg(v: Option<&Value>) -> Result<Rows, Error> {
        Ok(match v {
            None | Some(Value::Null) | Some(Value::Bool(false)) => Rows::None,
            Some(Value::Bool(true)) => Rows::All,
            Some(Value::String(s)) => match s.trim().to_ascii_lowercase().replace('-', "_").as_str() {
                "all" => Rows::All,
                "not_ok" => Rows::NotOk,
                "missing" => Rows::Missing,
                "failed" => Rows::Failed,
                "pending" => Rows::Pending,
                other => return Err(Error::invalid(format!(
                    "\"capabilities\" must be true, false, \"all\", \"not_ok\", \"missing\", \"failed\" or \"pending\" (not \"{other}\")."))),
            },
            Some(_) => return Err(Error::invalid("\"capabilities\" must be true, false or one of \"all\", \"not_ok\", \"missing\", \"failed\", \"pending\".")),
        })
    }

    fn name(self) -> &'static str {
        match self {
            Rows::None => "none",
            Rows::All => "all",
            Rows::NotOk => "not_ok",
            Rows::Missing => "missing",
            Rows::Failed => "failed",
            Rows::Pending => "pending",
        }
    }

    fn takes(self, class: Class) -> bool {
        match self {
            Rows::None => false,
            Rows::All => true,
            Rows::NotOk => class != Class::Ok,
            Rows::Missing => class == Class::Missing,
            Rows::Failed => class == Class::Failed,
            Rows::Pending => class == Class::Pending,
        }
    }
}

/// What a capability row says, as the counts group it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Class {
    /// available
    Ok,
    /// pending (its service or game test has not answered yet)
    Pending,
    /// unavailable, faulted (it was there and broke)
    Failed,
    /// unavailable for another reason (symbol-missing, service-missing, policy, needs-kiln-client ...)
    Missing,
    /// unavailable, wrong-side: a capability of the other side (a client one on a server), as expected
    OtherSide,
    /// unavailable, reserved (0.2.0-dev.33.22): this version of Kiln does not build it; not a fault or a hold
    NotInVersion,
    /// A future state or a contradictory claim of availability.
    Other,
}

fn class(row: &Value) -> Class {
    let reason = row["reason"].as_str().unwrap_or("");
    match row["state"].as_str().unwrap_or("") {
        "available" if reason == "none" => Class::Ok,
        "pending" => Class::Pending,
        "unavailable" if reason == "faulted" => Class::Failed,
        "unavailable" if reason == "wrong-side" => Class::OtherSide,
        "unavailable" if reason == "reserved" => Class::NotInVersion,
        "unavailable" => Class::Missing,
        _ => Class::Other,
    }
}

/// The counts of a capability report's rows: total, ok, pending, missing, failed, otherSide, notInVersion, other, and how
/// many of the rows that are not ok have each reason.
pub fn counts(rows: &[Value]) -> Value {
    let (mut ok, mut pending, mut missing, mut failed, mut other_side, mut other) = (0u64, 0u64, 0u64, 0u64, 0u64, 0u64);
    let mut not_in_version = 0u64;
    let mut by_reason: std::collections::BTreeMap<String, u64> = Default::default();
    for r in rows {
        let c = class(r);
        match c {
            Class::Ok => ok += 1,
            Class::Pending => pending += 1,
            Class::Missing => missing += 1,
            Class::Failed => failed += 1,
            Class::OtherSide => other_side += 1,
            Class::NotInVersion => not_in_version += 1,
            Class::Other => other += 1,
        }
        if c != Class::Ok && c != Class::Pending {
            *by_reason.entry(r["reason"].as_str().unwrap_or("unknown").to_string()).or_default() += 1;
        }
    }
    json!({"total": rows.len(), "ok": ok, "pending": pending, "missing": missing, "failed": failed, "otherSide": other_side,
           "notInVersion": not_in_version, "other": other, "byReason": by_reason})
}

/// A status's `capabilities` (the report, or null: none for this run) with its rows replaced by their counts, and the
/// rows `rows` asks for under `rows` (with `rowsFilter`).
fn capability_report(caps: &Value, rows: Rows) -> Value {
    let Some(m) = caps.as_object() else { return Value::Null };
    let all: &[Value] = m.get("capabilities").and_then(Value::as_array).map_or(&[], Vec::as_slice);
    let mut out: Map<String, Value> = m.iter().filter(|(k, _)| k.as_str() != "capabilities").map(|(k, v)| (k.clone(), v.clone())).collect();
    out.insert("counts".into(), counts(all));
    if rows == Rows::None {
        out.insert("rows".into(), ROWS_HINT.into());
    } else {
        out.insert("rowsFilter".into(), rows.name().into());
        out.insert("rows".into(), all.iter().filter(|r| rows.takes(class(r))).cloned().collect::<Vec<_>>().into());
    }
    Value::Object(out)
}

/// `server_status`'s answer: the whole status, its capability rows counted, and listed as `rows` asks.
pub fn with_capabilities(mut status: Value, rows: Rows) -> Value {
    if let Some(caps) = status.get("capabilities") {
        let c = capability_report(caps, rows);
        status["capabilities"] = c;
    }
    status
}

/// The tasks whose result is a server's status: Start, Stop, Restart (the launcher's buttons and the AI tools), and the
/// restart the launcher's supervision starts.
pub const SERVER_RUN_TASKS: &[&str] = &["server_start", "server_stop", "server_restart", "server_supervise_restart"];

/// A task result that is a server's status (a Start, Stop or Restart's), to be given as [`server`].
pub fn is_server_status(kind: &str, result: &Value) -> bool {
    SERVER_RUN_TASKS.contains(&kind)
        && result.get("id").is_some_and(Value::is_string)
        && result.get("state").is_some_and(Value::is_string)
        && (result.get("boot").is_some() || result.get("capabilities").is_some())
}

fn pick(from: &Value, keys: &[&str]) -> Value {
    let mut m = Map::new();
    for k in keys {
        if let Some(v) = from.get(*k).filter(|v| !v.is_null()) {
            m.insert((*k).into(), v.clone());
        }
    }
    Value::Object(m)
}

/// Counts by `field` of `list`'s items, and the items whose `field` is not `fine` (each as `keep`'s fields).
fn states(list: Option<&Value>, field: &str, fine: &str, keep: &[&str]) -> Value {
    let items: &[Value] = list.and_then(Value::as_array).map_or(&[], Vec::as_slice);
    let mut by: std::collections::BTreeMap<String, u64> = Default::default();
    let mut not_fine = Vec::new();
    for i in items {
        let s = i[field].as_str().unwrap_or("unknown");
        *by.entry(s.to_string()).or_default() += 1;
        if s != fine {
            not_fine.push(pick(i, keep));
        }
    }
    json!({"counts": by, "notOk": not_fine})
}

/// A server's status in brief (a server task's result): its state, Kiln's version, the boot's errors, how its mods
/// loaded (`mods`: the server's mods with their load state, server_mods' list; boot's plugins and DLL chain as counts
/// plus the ones that did not load), the capability counts (no rows: [`ROWS_HINT`]), the build check and any notice.
pub fn server(status: &Value, mods: Option<&Value>) -> Value {
    let mut out = pick(status, &["id", "state", "pid", "uptimeS", "lastStartS", "players", "kiln", "installed", "build", "endpoint",
        "stillRunning", "pack", "kilnSilent", "pendingMaterials"]);
    let boot = &status["boot"];
    out["boot"] = if boot.is_object() {
        let mut b = pick(boot, &["kiln", "abi", "side", "started", "written", "bootMs", "policy", "unverifiedAllowed", "hooks", "safeIdle",
            "native", "clr"]);
        b["errors"] = boot.get("errors").cloned().unwrap_or_else(|| json!([]));
        b["profile"] = pick(&boot["profile"], &["mode", "id", "name", "error", "counts"]);
        b["exe"] = pick(&boot["exe"], &["name", "verified"]);
        b["plugins"] = states(boot.get("plugins"), "status", "loaded", &["file", "id", "version", "status", "error"]);
        b["chain"] = states(boot.get("chain"), "status", "loaded", &["path", "source", "status", "detail", "error"]);
        b
    } else {
        Value::Null
    };
    out["mods"] = match mods.and_then(Value::as_array) {
        Some(list) => list.iter().map(|m| {
            let mut v = pick(m, &["id", "name", "version", "kind", "enabled", "state", "folderConflict"]);
            if m["state"].is_null() {
                v["state"] = Value::Null;
            }
            v
        }).collect::<Vec<_>>().into(),
        None => Value::Null,
    };
    out["capabilities"] = match status.get("capabilities").filter(|c| c.is_object()) {
        Some(c) => {
            let rows: &[Value] = c.get("capabilities").and_then(Value::as_array).map_or(&[], Vec::as_slice);
            let mut v = pick(c, &["kiln", "side", "generation", "written"]);
            v["counts"] = counts(rows);
            v["rows"] = ROWS_HINT.into();
            v
        }
        None => Value::Null,
    };
    out["more"] = "server_status: the whole status (with \"capabilities\" for the capability rows); server_mods: the mods' files; \
                   logs_read: the server's logs.".into();
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A 32.35 Steam server's status as its Start task answered: 870 capability rows.
    pub(crate) fn status() -> Value {
        let rows: Vec<Value> = (0..870)
            .map(|i| {
                let (state, reason) = match i % 10 {
                    0 => ("unavailable", "symbol-missing"),
                    1 => ("unavailable", "faulted"),
                    2 => ("pending", "none"),
                    3 => ("unavailable", "wrong-side"),
                    _ => ("available", "none"),
                };
                json!({"name": format!("feature.f{i}"), "state": state, "reason": reason, "reasonText": format!("row {i} {}", "t".repeat(150)), "source": "kiln-core"})
            })
            .collect();
        json!({
            "id": "lab", "state": "running", "pid": 4242, "uptimeS": 61, "lastStartS": 40, "players": 0, "kiln": "0.2.0-dev.32.35",
            "installed": "0.2.0-dev.32.35",
            "boot": {
                "format": 1, "kiln": "0.2.0-dev.32.35", "pid": 4242, "written": "2026-12-10T18:00:00Z", "side": "server", "hooks": true,
                "exe": {"name": "enshrouded_server.exe", "sha256": "a".repeat(64), "verified": true},
                "profile": {"mode": "active", "id": "p1", "name": "Server set", "generation": 3, "configDir": "C:/x"},
                "paths": {"game": "C:/servers/lab"}, "services": (0..120).map(|i| format!("kiln.s{i}")).collect::<Vec<_>>(),
                "plugins": [{"file": "a.dll", "id": "a", "version": "1", "status": "loaded"}, {"file": "b.dll", "id": "b", "status": "failed", "error": "bad image"}],
                "chain": [{"path": "x.dll", "source": "chain", "status": "loaded"}],
                "native": {"loaded": 2, "failed": 0, "pending": 0},
                "errors": ["mod b failed to load"],
            },
            "capabilities": {"format": 1, "kiln": "0.2.0-dev.32.35", "pid": 4242, "written": "2026-12-10T18:00:01Z", "side": "server",
                             "exe": {"sha256": "a".repeat(64), "verified": true}, "hooks": true, "generation": 5, "capabilities": rows},
            "build": {"sha256": "a".repeat(64), "short": "aaaaaaaaaaaa", "known": true, "from": "game", "policy": "verified"},
            "endpoint": null,
        })
    }

    #[test]
    fn contradictory_success_stays_in_not_ok_and_out_of_the_task_success_count() {
        let mut st = status();
        st["capabilities"]["capabilities"] = json!([
            {"name":"a", "state":"available", "reason":"none"},
            {"name":"b", "state":"available", "reason":"policy"},
            {"name":"c", "state":"available", "reason":"faulted"},
            {"name":"d", "state":"available", "reason":"service-missing"},
            {"name":"e", "state":"available", "reason":"other-14"},
            {"name":"f", "state":"unavailable", "reason":"reserved"}
        ]);
        let task = server(&st, None);
        let report = with_capabilities(st, Rows::NotOk);
        let counts = &report["capabilities"]["counts"];
        assert_eq!(*counts, task["capabilities"]["counts"]);
        assert_eq!(counts["ok"], 1);
        assert_eq!(counts["other"], 4);
        assert_eq!(counts["notInVersion"], 1);
        assert_eq!(report["capabilities"]["rows"].as_array().unwrap().len(), 5);
    }

    #[test]
    fn a_server_tasks_result_is_a_summary_without_the_rows() {
        let st = status();
        assert!(serde_json::to_string_pretty(&st).unwrap().len() > 200 * 1024);
        assert!(is_server_status("server_start", &st) && is_server_status("server_supervise_restart", &st));
        assert!(!is_server_status("library_add", &st) && !is_server_status("server_update", &st) && !is_server_status("server_start", &json!({"id": "lab"})));
        let mods = json!([{"id": "night-owl", "name": "Night Owl", "version": "1.0.0", "folder": "night-owl", "enabled": true, "state": "loaded", "kind": "kiln"},
                          {"id": "broken", "version": "0.1.0", "folder": "broken", "enabled": true, "state": "failed"},
                          {"id": "off", "folder": "off", "enabled": false, "state": null, "folderConflict": true}]);
        let s = server(&st, Some(&mods));
        let text = serde_json::to_string_pretty(&s).unwrap();
        assert!(text.len() < 8 * 1024, "{}", text.len());
        assert!(!text.contains("feature.f1") && !text.contains("kiln.s1"), "{text}");
        assert_eq!((s["id"].as_str(), s["state"].as_str(), s["kiln"].as_str()), (Some("lab"), Some("running"), Some("0.2.0-dev.32.35")));
        assert_eq!(s["boot"]["errors"], json!(["mod b failed to load"]));
        assert_eq!(s["boot"]["plugins"]["counts"], json!({"loaded": 1, "failed": 1}));
        assert_eq!(s["boot"]["plugins"]["notOk"][0]["error"], "bad image");
        assert_eq!(s["boot"]["chain"]["notOk"], json!([]));
        assert_eq!(s["mods"][1], json!({"id": "broken", "version": "0.1.0", "enabled": true, "state": "failed"}));
        assert_eq!(s["mods"][2], json!({"id": "off", "enabled": false, "state": null, "folderConflict": true}));
        let c = &s["capabilities"]["counts"];
        assert_eq!((c["total"].as_u64(), c["ok"].as_u64(), c["missing"].as_u64(), c["failed"].as_u64(), c["pending"].as_u64(), c["otherSide"].as_u64()),
                   (Some(870), Some(522), Some(87), Some(87), Some(87), Some(87)));
        assert_eq!(c["byReason"], json!({"symbol-missing": 87, "faulted": 87, "wrong-side": 87}));
        assert!(s["capabilities"]["rows"].as_str().unwrap().contains("server_status"));
        assert_eq!(s["build"]["known"], true);
        // no boot, no report (a stopped server)
        let stopped = server(&json!({"id": "lab", "state": "stopped", "boot": null, "capabilities": null}), None);
        assert_eq!((stopped["boot"].clone(), stopped["capabilities"].clone(), stopped["mods"].clone()), (Value::Null, Value::Null, Value::Null));
        // waiting materials stay on both server_status and the task summary
        let mut with_pending = status();
        let pending = json!({"count": 3, "mods": [{"id": "brick-pack", "name": "Brick Pack", "count": 3}]});
        with_pending["pendingMaterials"] = pending.clone();
        assert_eq!(server(&with_pending, None)["pendingMaterials"], pending);
        assert_eq!(with_capabilities(with_pending, Rows::None)["pendingMaterials"], pending);
    }

    #[test]
    fn server_status_lists_the_rows_only_when_asked() {
        let counts_only = with_capabilities(status(), Rows::None);
        assert_eq!(counts_only["capabilities"]["counts"]["total"], 870);
        assert!(counts_only["capabilities"]["rows"].is_string());
        assert!(counts_only["capabilities"].get("capabilities").is_none());
        // the rest of the status stays whole
        assert_eq!(counts_only["boot"]["services"].as_array().map(Vec::len), Some(120));
        let n = |r: Rows| with_capabilities(status(), r)["capabilities"]["rows"].as_array().map(Vec::len);
        assert_eq!((n(Rows::All), n(Rows::NotOk), n(Rows::Missing), n(Rows::Failed), n(Rows::Pending)), (Some(870), Some(348), Some(87), Some(87), Some(87)));
        let failed = with_capabilities(status(), Rows::Failed);
        assert_eq!(failed["capabilities"]["rowsFilter"], "failed");
        assert!(failed["capabilities"]["rows"].as_array().unwrap().iter().all(|r| r["reason"] == "faulted"));
        // a status without a report stays null
        assert_eq!(with_capabilities(json!({"capabilities": null}), Rows::All)["capabilities"], Value::Null);
        // the argument
        assert_eq!(Rows::from_arg(None).unwrap(), Rows::None);
        assert_eq!(Rows::from_arg(Some(&json!(true))).unwrap(), Rows::All);
        assert_eq!(Rows::from_arg(Some(&json!(false))).unwrap(), Rows::None);
        assert_eq!(Rows::from_arg(Some(&json!("not-ok"))).unwrap(), Rows::NotOk);
        assert_eq!(Rows::from_arg(Some(&json!("Missing"))).unwrap(), Rows::Missing);
        assert_eq!(Rows::from_arg(Some(&Value::Null)).unwrap(), Rows::None);
        for bad in [json!("broken"), json!("none"), json!(3), json!(["all"]), json!({"all": true})] {
            let e = Rows::from_arg(Some(&bad)).unwrap_err();
            assert!(e.code == kiln_manage::ErrorCode::InvalidArgument && e.message.contains("\"capabilities\""), "{bad}: {e:?}");
        }
    }

    /// 0.2.0-dev.33.22: a feature this version of Kiln does not build (`unavailable`, reason `reserved`) is counted apart, as the
    /// launcher's Build & features panel lists it under "Not in this version": not `missing`, still in `not_ok`. Only that
    /// exact state and reason; a newer reason or an unknown state stays where it was.
    #[test]
    fn rows_not_in_this_version_are_counted_apart_from_missing_ones() {
        let row = |name: &str, state: &str, reason: &str| json!({"name": name, "state": state, "reason": reason, "reasonText": "", "source": "core"});
        let rows = vec![row("a", "unavailable", "reserved"), row("b", "unavailable", "reserved"), row("c", "unavailable", "policy"),
                        row("d", "unavailable", "other-14"), row("e", "future", "reserved"), row("f", "unavailable", "Reserved"),
                        row("g", "available", "none"), row("h", "pending", "session")];
        let c = counts(&rows);
        assert_eq!((c["total"].as_u64(), c["ok"].as_u64(), c["pending"].as_u64(), c["missing"].as_u64(), c["notInVersion"].as_u64(), c["other"].as_u64()),
                   (Some(8), Some(1), Some(1), Some(3), Some(2), Some(1)));
        assert_eq!(c["byReason"], json!({"reserved": 3, "policy": 1, "other-14": 1, "Reserved": 1}));
        let mut st = status();
        st["capabilities"]["capabilities"] = Value::Array(rows);
        let names = |r: Rows| with_capabilities(st.clone(), r)["capabilities"]["rows"].as_array().unwrap().iter()
            .map(|x| x["name"].as_str().unwrap().to_string()).collect::<Vec<_>>();
        assert_eq!(names(Rows::Missing), ["c", "d", "f"]);
        assert_eq!(names(Rows::NotOk), ["a", "b", "c", "d", "e", "f", "h"]);
        assert_eq!(class(&row("bad", "available", "reserved")), Class::Other);
        assert_eq!(class(&row("waiting", "pending", "reserved")), Class::Pending);
        assert_eq!(class(&row("old", "unavailable", "other-13")), Class::Missing);
        // the 870-row report of an older Kiln has none
        assert_eq!(counts(status()["capabilities"]["capabilities"].as_array().unwrap())["notInVersion"], 0);
    }
}
