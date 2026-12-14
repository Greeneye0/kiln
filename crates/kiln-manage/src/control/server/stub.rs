//! A host for tests (this crate's, lane D's client tests and lane E's): it records calls, keeps a settable state,
//! serves a few `host.*` ops, maps areas to folders and pushes `host.tasks` on demand. Not a real backend.

use super::{BoxFut, Caller, HostOps, HostSnapshot, OpCtx, OpError, OpResult, Subscription};
use crate::control::proto::{Area, HostState, code};
use serde_json::{Map, Value, json};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use tokio::sync::{mpsc, watch};

pub struct StubHost {
    state: watch::Sender<HostSnapshot>,
    areas: Mutex<HashMap<(Area, Option<String>), PathBuf>>,
    save_dir: Mutex<Option<PathBuf>>,
    /// `(user, op, args)` of every call that reached the host.
    pub calls: Mutex<Vec<(String, String, Map<String, Value>)>>,
    tasks: Mutex<Vec<mpsc::Sender<Value>>>,
}

impl StubHost {
    pub fn new() -> Arc<StubHost> {
        let (state, _) = watch::channel(HostSnapshot::new(HostState::Stopped));
        Arc::new(StubHost { state, areas: Mutex::new(HashMap::new()), save_dir: Mutex::new(None), calls: Mutex::new(Vec::new()), tasks: Mutex::new(Vec::new()) })
    }

    pub fn set_state(&self, s: HostState) {
        self.state.send_replace(HostSnapshot::new(s));
    }

    pub fn set_area(&self, area: Area, sub: Option<&str>, dir: PathBuf) {
        self.areas.lock().unwrap().insert((area, sub.map(String::from)), dir);
    }

    pub fn set_save_dir(&self, dir: Option<PathBuf>) {
        *self.save_dir.lock().unwrap() = dir;
    }

    /// Sends one `host.tasks` push to every subscriber.
    pub fn push_task(&self, v: Value) {
        self.tasks.lock().unwrap().retain(|tx| tx.try_send(v.clone()).is_ok() || !tx.is_closed());
    }

    pub fn ops_called(&self) -> Vec<String> {
        self.calls.lock().unwrap().iter().map(|(_, op, _)| op.clone()).collect()
    }
}

impl HostOps for StubHost {
    fn kind(&self) -> &str {
        "stub"
    }

    fn state(&self) -> watch::Receiver<HostSnapshot> {
        self.state.subscribe()
    }

    fn call(&self, ctx: OpCtx, caller: Caller, op: String, args: Map<String, Value>) -> BoxFut<'_, OpResult> {
        Box::pin(async move {
            self.calls.lock().unwrap().push((caller.user.clone(), op.clone(), args.clone()));
            match op.as_str() {
                "host.status" => {
                    let s = self.state.borrow().clone();
                    Ok(json!({"kind": "stub", "state": s.state, "since": s.since, "held": s.held, "heldBy": s.held_by, "game": {"up": false}}))
                }
                "host.start" => {
                    self.set_state(HostState::Running);
                    Ok(json!({"task": "stub-start"}))
                }
                "host.stop" => {
                    self.set_state(HostState::Held);
                    Ok(json!({"task": "stub-stop"}))
                }
                "host.logs" => Ok(json!({"file": args.get("file").cloned().unwrap_or(json!("game")), "lines": ["one", "two"], "size": 8})),
                "host.mods_add" => {
                    let id = args.get("upload").and_then(Value::as_str).ok_or_else(|| OpError::new(code::INVALID_ARGUMENT, "upload is required"))?;
                    let up = ctx.take_upload(&caller, id)?;
                    let name = args.get("name").and_then(Value::as_str).unwrap_or("mod.bin").to_string();
                    let jail = ctx.jail(Area::Mods, None)?;
                    let mut f = std::fs::File::open(&up.path).map_err(|e| OpError::new(code::OP_FAILED, e.to_string()))?;
                    let w = jail.write(&name, &mut f, up.bytes, &ctx.disk_guard(), true)?;
                    Ok(json!({"name": name, "bytes": w.bytes, "sha256": w.sha256}))
                }
                _ => Ok(json!({"stub": op})),
            }
        })
    }

    fn area_root(&self, area: Area, sub: Option<&str>) -> Option<PathBuf> {
        self.areas.lock().unwrap().get(&(area, sub.map(String::from))).cloned()
    }

    fn save_dir(&self) -> Option<PathBuf> {
        self.save_dir.lock().unwrap().clone()
    }

    fn subscribe(&self, topic: &str) -> Option<Subscription> {
        if topic != "host.tasks" {
            return None;
        }
        let (tx, rx) = mpsc::channel(64);
        self.tasks.lock().unwrap().push(tx);
        Some(Subscription { rx, guard: None })
    }
}
