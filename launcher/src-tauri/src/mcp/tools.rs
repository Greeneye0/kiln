//! The tool registry and the one way a tool runs ([`call`]): the data folder's gate (as for the Tauri command the tool
//! wraps), the confirm rules for destructive tools (`confirm: true` from the agent AND the player's Yes in the launcher),
//! a time limit, credential fields blanked in every answer (nothing else: [`super::redact::secrets`]), a size cap that
//! keeps the answer valid JSON ([`super::fit`]), and
//! launcher.log for every state-changing call. Each tool
//! calls the same function its Tauri command calls (mcp/read.rs, mcp/change.rs, mcp/destructive.rs, mcp/package.rs).

use super::confirm::Question;
use super::host::Host;
use crate::commands::app::Sink;
use kiln_manage::{Error, ErrorCode};
use serde_json::{Value, json};
use std::future::Future;
use std::pin::Pin;
use std::sync::Arc;
use std::time::Duration;
use tokio_util::sync::CancellationToken;

/// What a tool does to the player's things.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Kind {
    /// Reads only (MCP annotations: readOnlyHint).
    Read,
    /// Changes something the player can undo or redo (logged).
    Change,
    /// Removes or overwrites (destructiveHint): needs `confirm: true` and the player's Yes in the launcher (logged).
    Destructive,
}

/// What every tool gets.
pub struct Ctx {
    pub host: Arc<dyn Host>,
    /// Cancelled when the call ends before its answer (rmcp's token of the request: the client went away, the server
    /// stops): a question the tool asks goes then ([`Ctx::ask_player`]).
    pub cancel: CancellationToken,
}

impl Ctx {
    /// Where the commands a tool runs send their events (`kiln://task` ...): the launcher's window, as for its buttons
    /// (a test's host without a window: its own list).
    pub fn sink(&self) -> Sink {
        match self.host.app() {
            Some(app) => Sink::App(app),
            None => {
                let h = self.host.clone();
                Sink::Fn(Arc::new(move |event, payload| h.emit(event, payload)))
            }
        }
    }

    /// Asks the player in the launcher (a package not built on this PC, a yes a server's mods need): Ok on Yes, refused
    /// on No or no answer in time.
    pub async fn ask_player(&self, tool: &str, q: &Question) -> Result<(), Error> {
        match super::confirm::ask_until(self.host.as_ref(), tool, q, super::confirm::timeout(), &self.cancel).await {
            super::confirm::Answer::Yes => Ok(()),
            super::confirm::Answer::No => Err(Error::new(ErrorCode::Refused, "The player said no in the launcher: nothing was done.")),
            super::confirm::Answer::TimedOut => {
                Err(Error::new(ErrorCode::Refused, "The player did not answer the launcher's question in time: nothing was done."))
            }
            super::confirm::Answer::Gone => Err(Error::new(ErrorCode::Refused, "The call ended before the player answered: nothing was done.")),
            super::confirm::Answer::Busy => Err(Error::new(ErrorCode::Busy, format!(
                "The player has {} questions from AI assistants waiting in the launcher: nothing was done. Ask again once they are answered.",
                super::confirm::MAX_OPEN))),
        }
    }
}

pub type Answer = Pin<Box<dyn Future<Output = Result<Value, Error>> + Send>>;
pub type Run = fn(Arc<Ctx>, Value) -> Answer;
/// A destructive tool's question for the player, from its arguments (it may look things up: a server's name and folder).
/// Err: the arguments name nothing it could act on (the tool's own error).
pub type Ask = fn(Value) -> Pin<Box<dyn Future<Output = Result<Question, Error>> + Send>>;

pub struct ToolDef {
    pub name: &'static str,
    pub title: &'static str,
    pub description: &'static str,
    /// The arguments' JSON schema (an object).
    pub schema: Value,
    pub kind: Kind,
    /// It talks to the internet (updates_check).
    pub open_world: bool,
    /// The Tauri command whose gate it passes (crate::folder::Folder::command_refusal).
    pub gate: &'static str,
    pub run: Run,
    /// Destructive tools: what the confirm popup says.
    pub question: Option<Ask>,
}

/// Every tool the server lists, in [`ORDER`].
pub fn all() -> Vec<ToolDef> {
    let mut t = super::read::tools();
    t.extend(super::change::tools());
    t.extend(super::package::tools());
    t.extend(super::destructive::tools());
    t.sort_by_key(|d| ORDER.iter().position(|n| *n == d.name).unwrap_or(usize::MAX));
    t
}

/// The argument a destructive tool's run finds what the player was shown in ([`Question::keep`]); an agent's own value
/// of it is dropped.
pub const SHOWN: &str = "__shown";

/// What the player was shown, for a destructive tool's run.
pub fn shown(args: &Value) -> &Value {
    args.get(SHOWN).unwrap_or(&Value::Null)
}

/// Change tools that may remove something, and then ask as a destructive tool does (`confirm: true` and the player's
/// Yes): MCP's destructiveHint is on for them too.
pub const MAY_REMOVE: &[&str] = &["server_mods_sync"];

/// The order tools/list gives them in: the read-only tools, the change tools, the destructive tools.
pub const ORDER: &[&str] = &[
    "status", "profiles_list", "profile_get", "mods_list", "logs_list", "logs_read", "crash_reports", "diagnose", "doctor_scan", "servers_list",
    "server_status", "server_mods", "server_backups", "saves_list", "saves_backups", "package_inspect", "updates_check", "task_get",
    "library_add", "profile_set_mods", "profile_activate", "package_install", "server_create", "server_start",
    "server_stop", "server_restart", "server_update", "server_deploy", "server_mods_add", "server_mods_sync", "server_backup_create",
    "server_remove", "server_backup_restore", "saves_restore", "saves_delete", "profile_delete", "library_remove", "pack_uninstall",
    "server_mods_remove", "doctor_repair", "doctor_undo",
];

/// A tool's answer for a long job: the task id to poll with `task_get`.
pub fn task(id: String) -> Value {
    json!({"taskId": id, "next": "Poll task_get with this task_id (wait_s up to 60) for its progress and result."})
}

/// How long a tool may take (a long job returns a task id at once: `task_get`).
pub const TIME_LIMIT: Duration = Duration::from_secs(90);
/// The most bytes one answer's MCP message carries, its text escaped in it (super::fit: an answer longer is shortened as
/// JSON, never cut as text; the text itself takes at most super::fit::TEXT_MAX).
pub const MAX_TEXT: usize = super::fit::MAX_BYTES;

/// The schema helpers the tool lists use.
pub fn obj(props: Value, required: &[&str]) -> Value {
    json!({"type": "object", "properties": props, "required": required, "additionalProperties": false})
}
pub fn st(desc: &str) -> Value {
    json!({"type": "string", "description": desc, "maxLength": 512})
}
pub fn int(desc: &str, min: u64, max: u64) -> Value {
    json!({"type": "integer", "description": desc, "minimum": min, "maximum": max})
}
pub fn boolean(desc: &str) -> Value {
    json!({"type": "boolean", "description": desc})
}
pub fn en(desc: &str, values: &[&str]) -> Value {
    json!({"type": "string", "description": desc, "enum": values})
}
/// `confirm`, which every destructive tool takes.
pub fn confirm_prop() -> Value {
    boolean("Must be true: you confirm the player asked for this. The launcher then asks the player too.")
}

/// Runs tool `name`: (text, is_error). None: there is no such tool.
pub async fn call(ctx: Arc<Ctx>, defs: &[ToolDef], name: &str, args: Value) -> Option<(String, bool)> {
    let def = defs.iter().find(|t| t.name == name)?;
    let args = if args.is_null() { json!({}) } else { args };
    let out = run_checked(ctx, def, args.clone()).await;
    if def.kind != Kind::Read {
        let outcome = match &out {
            Ok(v) => match v.get("taskId").and_then(Value::as_str) {
                Some(id) => format!("started task {id}"),
                None => "done".to_string(),
            },
            Err(e) => format!("refused or failed: [{}] {}", e.code.as_str(), e.message),
        };
        super::audit::change(def.name, &args, &outcome);
    }
    // the launcher's data as it is (paths, names, Steam ids, addresses, URLs): the player's own assistant on this PC
    // sees what the launcher's pages show; only credential fields are blanked (0.2.0-dev.32.36)
    // at most MAX_TEXT bytes as the MCP message carries it, shortened as JSON so it always parses (super::fit), with where
    // the whole data is; credentials are blanked first, so a shortened answer holds only what the whole one would
    use super::fit::{TEXT_MAX, fit, fit_with, prefix_within, wire_len};
    let hint = super::fit::hint(def.name);
    Some(match out {
        Ok(v) => (fit(super::redact::secrets(v), TEXT_MAX, hint), false),
        Err(e) => {
            // the message (at most half the cap), then its detail as JSON in the rest
            let mut t = format!("[{}] {}", e.code.as_str(), e.message);
            if wire_len(&t) > TEXT_MAX / 2 {
                t.truncate(prefix_within(&t, TEXT_MAX / 2 - 8));
                t.push_str(" ...");
            }
            if let Some(d) = e.detail {
                t.push('\n');
                let room = TEXT_MAX - wire_len(&t);
                t.push_str(&fit_with(super::redact::secrets(d), room, hint, false));
            }
            (t, true)
        }
    })
}

async fn run_checked(ctx: Arc<Ctx>, def: &ToolDef, mut args: Value) -> Result<Value, Error> {
    let Some(given) = args.as_object_mut() else {
        return Err(Error::invalid("The arguments must be an object."));
    };
    given.remove(SHOWN);
    if let Some(e) = crate::folder::current().command_refusal(def.gate) {
        return Err(e);
    }
    if def.kind == Kind::Destructive {
        if args.get("confirm").and_then(Value::as_bool) != Some(true) {
            return Err(Error::new(ErrorCode::ConsentRequired,
                format!("{} removes or overwrites something: call it again with \"confirm\": true once the player asked for it; the launcher then asks the player too.", def.name)));
        }
        let q = match def.question {
            Some(q) => q(args.clone()).await?,
            None => Question::new("generic", &[("tool", def.name)]),
        };
        ctx.ask_player(def.name, &q).await?;
        args[SHOWN] = q.keep;
    }
    match tokio::time::timeout(TIME_LIMIT, (def.run)(ctx, args)).await {
        Ok(r) => r,
        Err(_) => Err(Error::new(ErrorCode::Timeout, format!("{} took longer than {} s.", def.name, TIME_LIMIT.as_secs()))),
    }
}

// ---------------------------------------------------------------- argument helpers

pub fn str_arg(args: &Value, name: &str) -> Result<String, Error> {
    opt_str(args, name)?.ok_or_else(|| Error::invalid(format!("\"{name}\" is needed.")))
}

pub fn opt_str(args: &Value, name: &str) -> Result<Option<String>, Error> {
    match args.get(name) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(s)) if !s.trim().is_empty() => Ok(Some(s.trim().to_string())),
        Some(_) => Err(Error::invalid(format!("\"{name}\" must be a non-empty string."))),
    }
}

pub fn opt_u64(args: &Value, name: &str, max: u64) -> Result<Option<u64>, Error> {
    match args.get(name) {
        None | Some(Value::Null) => Ok(None),
        Some(v) => v.as_u64().filter(|n| *n <= max).map(Some).ok_or_else(|| Error::invalid(format!("\"{name}\" must be a whole number from 0 to {max}."))),
    }
}

pub fn opt_bool(args: &Value, name: &str) -> Result<Option<bool>, Error> {
    match args.get(name) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::Bool(b)) => Ok(Some(*b)),
        Some(_) => Err(Error::invalid(format!("\"{name}\" must be true or false."))),
    }
}

/// A serializable answer as a value.
pub fn to_value<T: serde::Serialize>(v: T) -> Result<Value, Error> {
    serde_json::to_value(v).map_err(|e| Error::new(ErrorCode::Internal, e.to_string()))
}
