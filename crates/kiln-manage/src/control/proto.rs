//! `kiln-control/1`, the control port's wire contract (docs/kiln/launcher/control-port.md section 2). The daemon
//! ([`super::server`]) and the launcher's client share this module: paths, the login messages (section 3), the op and
//! role tables (sections 2.2 and 5), the file areas (section 6), the WebSocket's `hello`/`ready` (section 2.3), the
//! error body and the key pin (section 4). Nothing here does I/O.

use crate::admin::protocol::{Limits, ServerIdent};
use serde::{Deserialize, Serialize};

pub const PROTO: &str = "kiln-control/1";
/// The KAP protocol the WebSocket carries.
pub const KAP_PROTO: &str = "kap/1";
/// TCP, the query port's number by default.
pub const DEFAULT_PORT: u16 = 15637;
/// The only channel binding: RFC 9266.
pub const CBIND: &str = "tls-exporter";
/// RFC 9266's exporter label; the context is empty and the output 32 bytes.
pub const EXPORTER_LABEL: &[u8] = b"EXPORTER-Channel-Binding";
pub const CB_LEN: usize = 32;
/// The first line of the SCRAM `AuthMessage`.
pub const SCRAM_LABEL: &str = "kiln-control/1 scram";
/// `Authorization: Bearer kcs_<43 base64url chars>`: a session from a login.
pub const SESSION_PREFIX: &str = "kcs_";
/// `Authorization: Bearer kct_<id>_<secret>`: a script token the owner made.
pub const TOKEN_PREFIX: &str = "kct_";
/// A password the host chooses has at least this many characters (section 3; a default the owner may change).
pub const PASSWORD_MIN_CHARS: usize = 12;
/// Request headers, in all.
pub const MAX_HEADER_BYTES: usize = 16 * 1024;
/// A JSON request body (login, ops).
pub const MAX_JSON_BODY: usize = 1024 * 1024;
/// `PUT /v1/upload`: the optional SHA-256 (lower-case hex) the body must have.
pub const SHA256_HEADER: &str = "kiln-sha256";
/// A WebSocket close code: not signed in, or the session ended (final; admin-protocol.md section 12).
pub const CLOSE_NOT_SIGNED_IN: u16 = 4401;
/// A WebSocket close code: not allowed (final).
pub const CLOSE_NOT_ALLOWED: u16 = 4403;
/// `bye.reason` when the game came up or went down: reconnect for a fresh `ready`.
pub const BYE_GAME_UP: &str = "game_up";
pub const BYE_GAME_DOWN: &str = "game_down";

/// The HTTP paths (section 2.1).
pub mod path {
    pub const HEALTH: &str = "/v1/health";
    pub const LOGIN_START: &str = "/v1/login/start";
    pub const LOGIN_FINISH: &str = "/v1/login/finish";
    pub const LOGOUT: &str = "/v1/logout";
    /// WebSocket upgrade: KAP/1 frames, one per text message.
    pub const KAP: &str = "/v1/kap";
    /// `POST /v1/op/<name>`.
    pub const OP_PREFIX: &str = "/v1/op/";
    pub const UPLOAD: &str = "/v1/upload";
    /// `GET /v1/download/<area>/<path>` (`Range` works).
    pub const DOWNLOAD_PREFIX: &str = "/v1/download/";
}

// ---------------------------------------------------------------------------------------------------------------
// Roles

/// The three roles (section 5), ordered: viewer < operator < owner.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Role {
    Viewer,
    Operator,
    Owner,
}

impl Role {
    pub fn as_str(self) -> &'static str {
        match self {
            Role::Viewer => "viewer",
            Role::Operator => "operator",
            Role::Owner => "owner",
        }
    }

    pub fn parse(s: &str) -> Option<Role> {
        match s {
            "viewer" => Some(Role::Viewer),
            "operator" => Some(Role::Operator),
            "owner" => Some(Role::Owner),
            _ => None,
        }
    }
}

// ---------------------------------------------------------------------------------------------------------------
// The password hash's parameters

pub const KDF_ALG: &str = "argon2id";
/// The default and the client's floor: 64 MiB (in KiB), 3 passes, 1 lane.
pub const KDF_M: u32 = 65536;
pub const KDF_T: u32 = 3;
pub const KDF_P: u32 = 1;
/// The client's (and the server's) ceiling, so a hostile server cannot make a client allocate without bound:
/// 2 GiB, 64 passes, 16 lanes.
pub const KDF_MAX_M: u32 = 2 * 1024 * 1024;
pub const KDF_MAX_T: u32 = 64;
pub const KDF_MAX_P: u32 = 16;
/// A salt has at least this many bytes (the server makes 16).
pub const SALT_MIN: usize = 16;
pub const SALT_MAX: usize = 64;

/// `kdf = {alg: "argon2id", m, t, p}` (KiB, iterations, lanes).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Kdf {
    pub alg: String,
    pub m: u32,
    pub t: u32,
    pub p: u32,
}

impl Default for Kdf {
    fn default() -> Self {
        Kdf { alg: KDF_ALG.into(), m: KDF_M, t: KDF_T, p: KDF_P }
    }
}

impl Kdf {
    /// The form the `AuthMessage` carries: keys sorted, no spaces (`{"alg":"argon2id","m":65536,"p":1,"t":3}`).
    pub fn canonical_json(&self) -> String {
        format!(
            "{{\"alg\":{},\"m\":{},\"p\":{},\"t\":{}}}",
            serde_json::Value::String(self.alg.clone()),
            self.m,
            self.p,
            self.t
        )
    }

    /// The floor and the ceiling (section 3, "The client's floor"). The client refuses a server that offers less; the
    /// server refuses a verifier made with less. `Err` says why, in words.
    pub fn check(&self) -> std::result::Result<(), String> {
        if self.alg != KDF_ALG {
            return Err(format!("the password hash is {:?}, not argon2id", self.alg));
        }
        if self.m < KDF_M || self.t < KDF_T || self.p < 1 {
            return Err(format!(
                "the password hash is weaker than Kiln allows (m {} KiB, t {}, p {}; at least m {KDF_M}, t {KDF_T}, p 1)",
                self.m, self.t, self.p
            ));
        }
        if self.m > KDF_MAX_M || self.t > KDF_MAX_T || self.p > KDF_MAX_P || self.m < 8 * self.p {
            return Err(format!("the password hash asks too much (m {} KiB, t {}, p {})", self.m, self.t, self.p));
        }
        Ok(())
    }
}

/// What the server keeps per login, and what a client sends to set a password (`host.user_add`,
/// `host.user_set_verifier`): never the password. Bytes are lower-case hex.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Verifier {
    pub salt: String,
    pub kdf: Kdf,
    pub stored_key: String,
    pub server_key: String,
}

impl Verifier {
    /// The shape: salt of 16 to 64 bytes, keys of 32, the KDF within the floor and ceiling.
    pub fn check(&self) -> std::result::Result<(), String> {
        self.kdf.check()?;
        let salt = unhex(&self.salt).ok_or("the salt is not hex")?;
        if salt.len() < SALT_MIN || salt.len() > SALT_MAX {
            return Err(format!("the salt has {} bytes (16 to 64)", salt.len()));
        }
        for (k, v) in [("storedKey", &self.stored_key), ("serverKey", &self.server_key)] {
            if unhex(v).map(|b| b.len()) != Some(32) {
                return Err(format!("{k} is not 32 bytes of hex"));
            }
        }
        Ok(())
    }
}

// ---------------------------------------------------------------------------------------------------------------
// Login (section 3)

/// `POST /v1/login/start`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct LoginStart {
    pub user: String,
    /// 32 random bytes, lower-case hex.
    pub cnonce: String,
    /// Always [`CBIND`].
    pub cbind: String,
}

/// Its answer. An unknown user gets a salt derived from a server secret, so it looks the same; it fails at finish.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct LoginChallenge {
    pub sid: String,
    pub snonce: String,
    pub salt: String,
    pub kdf: Kdf,
    /// The channel binding the server checks: [`CBIND`]. A client refuses an answer without it.
    #[serde(default)]
    pub cbind: Option<String>,
}

/// `POST /v1/login/finish`, sent over the TLS connection whose exporter the proof used.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct LoginFinish {
    pub sid: String,
    /// `ClientKey XOR HMAC(StoredKey, AuthMessage)`, hex.
    pub proof: String,
}

/// Its answer. The client checks `server_signature` before it uses `session`. `Debug` never prints the session.
#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LoginOk {
    /// `kcs_...`
    pub session: String,
    pub server_signature: String,
    pub role: Role,
    pub user: String,
    /// When the session ends at the latest (its maximum age), RFC 3339 UTC. Idle sessions end sooner.
    pub expires_at: String,
}

impl std::fmt::Debug for LoginOk {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("LoginOk")
            .field("session", &"<secret>")
            .field("server_signature", &self.server_signature)
            .field("role", &self.role)
            .field("user", &self.user)
            .field("expires_at", &self.expires_at)
            .finish()
    }
}

/// A login name: 1 to 64 of `A-Z a-z 0-9 . _ -`, not starting with `.` or `-`.
pub fn valid_user_name(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 64
        && !name.starts_with(['.', '-'])
        && name.bytes().all(|c| c.is_ascii_alphanumeric() || matches!(c, b'.' | b'_' | b'-'))
}

/// A password the host or a user chooses (the generated ones always pass): at least [`PASSWORD_MIN_CHARS`]
/// characters. Clients check it before they make a verifier; the daemon checks `KILN_CONTROL_PASSWORD`.
pub fn check_password_rules(password: &str) -> std::result::Result<(), String> {
    let n = password.chars().count();
    if n < PASSWORD_MIN_CHARS {
        return Err(format!("the password has {n} characters; it needs at least {PASSWORD_MIN_CHARS}"));
    }
    Ok(())
}

// ---------------------------------------------------------------------------------------------------------------
// Errors and health

/// `{ok: false, code, error}`: every refusal over HTTP, and the codes of a `res` the daemon answers itself.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ErrorBody {
    pub ok: bool,
    pub code: String,
    pub error: String,
    /// Extra facts: `disk_full` has `{need, free}`; `rate_limited` has `{retryAfter}`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub detail: Option<serde_json::Value>,
}

/// The codes the daemon answers. A KAP `res` from Kiln.Admin keeps its own (admin-protocol.md section 6).
pub mod code {
    pub const BAD_REQUEST: &str = "bad_request";
    pub const INVALID_ARGUMENT: &str = "invalid_argument";
    pub const AUTH_REQUIRED: &str = "auth_required";
    pub const AUTH_FAILED: &str = "auth_failed";
    pub const FORBIDDEN: &str = "forbidden";
    pub const NOT_FOUND: &str = "not_found";
    pub const UNKNOWN_OP: &str = "unknown_op";
    pub const METHOD: &str = "method_not_allowed";
    pub const CONFLICT: &str = "conflict";
    pub const REFUSED: &str = "refused";
    pub const OP_FAILED: &str = "op_failed";
    pub const LENGTH_REQUIRED: &str = "length_required";
    pub const TOO_LARGE: &str = "too_large";
    pub const HASH_MISMATCH: &str = "hash_mismatch";
    pub const RANGE: &str = "range_not_satisfiable";
    pub const RATE_LIMITED: &str = "rate_limited";
    pub const BUSY: &str = "busy";
    /// No place to sign this connection in (the port's 64, the 48 of logins that are not owners, or this login's 16):
    /// 503 with `Connection: close`; the request did nothing and may be sent again on a new connection.
    pub const FULL: &str = "full";
    pub const UNKNOWN_TOPIC: &str = "unknown_topic";
    /// A Kiln.Admin op while the game is down (a new KAP error code; older clients read it as `op_failed`).
    pub const GAME_DOWN: &str = "game_down";
    pub const SHUTTING_DOWN: &str = "shutting_down";
    pub const TIMEOUT: &str = "timeout";
    pub const DISK_FULL: &str = "disk_full";
    pub const INTERNAL: &str = "internal";
}

/// The HTTP status of a code (section 2.1): 400, 401, 403, 404, 409, 429, 503 and 507, plus 405, 411, 413, 416, 500.
pub fn http_status(code: &str) -> u16 {
    match code {
        code::BAD_REQUEST | code::INVALID_ARGUMENT | code::HASH_MISMATCH => 400,
        code::AUTH_REQUIRED | code::AUTH_FAILED => 401,
        code::FORBIDDEN => 403,
        code::NOT_FOUND | code::UNKNOWN_OP | code::UNKNOWN_TOPIC => 404,
        code::METHOD => 405,
        code::CONFLICT | code::REFUSED | code::OP_FAILED => 409,
        code::LENGTH_REQUIRED => 411,
        code::TOO_LARGE => 413,
        code::RANGE => 416,
        code::RATE_LIMITED => 429,
        code::BUSY | code::FULL | code::GAME_DOWN | code::SHUTTING_DOWN | code::TIMEOUT => 503,
        code::DISK_FULL => 507,
        _ => 500,
    }
}

/// The server's state (`/v1/health`, `host.status`, `host.state`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum HostState {
    Running,
    Stopped,
    Held,
    Starting,
    Stopping,
    Updating,
}

impl HostState {
    pub fn as_str(self) -> &'static str {
        match self {
            HostState::Running => "running",
            HostState::Stopped => "stopped",
            HostState::Held => "held",
            HostState::Starting => "starting",
            HostState::Stopping => "stopping",
            HostState::Updating => "updating",
        }
    }
}

/// `GET /v1/health`: exactly these three keys, nothing else (no name, no version).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Health {
    pub ok: bool,
    pub proto: String,
    pub state: HostState,
}

/// `PUT /v1/upload`'s answer. The upload is kept 1 hour, or until an op uses it.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct UploadOk {
    pub upload: String,
    pub bytes: u64,
    pub sha256: String,
}

// ---------------------------------------------------------------------------------------------------------------
// Ops (section 2.2) and the role filter (section 5)

/// When an op makes sense (informational: the host answers `refused` itself, e.g. `host.start` while running).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Game {
    Up,
    Down,
    Either,
}

/// A host op: the daemon's own (`host.*`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct HostOp {
    pub name: &'static str,
    /// The lowest role that may call it.
    pub role: Role,
    /// Changes something (audited; refused to a viewer whatever the table says).
    pub writes: bool,
    pub game: Game,
    /// Served by the daemon's core (logins, tokens, audit); the rest by the host backend.
    pub core: bool,
    /// Answers `{task}` at once; progress on `host.tasks`.
    pub task: bool,
}

const fn op(name: &'static str, role: Role, writes: bool, game: Game, core: bool, task: bool) -> HostOp {
    HostOp { name, role, writes, game, core, task }
}

use Game::{Down, Either, Up};
use Role::{Operator, Owner, Viewer};

/// Section 2.2's table.
pub const HOST_OPS: &[HostOp] = &[
    op("host.status", Viewer, false, Either, false, false),
    op("host.start", Operator, true, Down, false, true),
    op("host.stop", Operator, true, Up, false, true),
    op("host.restart", Operator, true, Either, false, true),
    op("host.update", Operator, true, Either, false, true),
    // `file: "manager"` is the owner's (see [`may_call_with`])
    op("host.logs", Viewer, false, Either, false, false),
    op("host.mods", Viewer, false, Either, false, false),
    op("host.mods_add", Operator, true, Either, false, true),
    op("host.mods_remove", Operator, true, Either, false, false),
    op("host.mods_set_enabled", Operator, true, Either, false, false),
    op("host.mods_removed", Operator, false, Either, false, false),
    op("host.mods_put_back", Operator, true, Either, false, false),
    op("host.settings_get", Viewer, false, Either, false, false),
    op("host.settings_set", Operator, true, Either, false, false),
    op("host.config_files", Operator, false, Either, false, false),
    op("host.config_get", Operator, false, Either, false, false),
    op("host.config_put", Operator, true, Either, false, false),
    op("host.backups", Viewer, false, Either, false, false),
    op("host.backup_create", Operator, true, Either, false, true),
    op("host.backup_restore", Operator, true, Either, false, true),
    op("host.backup_import", Operator, true, Either, false, false),
    op("host.backup_delete", Owner, true, Either, false, false),
    op("host.tasks", Viewer, false, Either, false, false),
    op("host.task_get", Viewer, false, Either, false, false),
    op("host.users", Owner, false, Either, true, false),
    op("host.user_add", Owner, true, Either, true, false),
    // a user may set their own login's verifier (see [`may_call_with`])
    op("host.user_set_verifier", Owner, true, Either, true, false),
    op("host.user_remove", Owner, true, Either, true, false),
    op("host.tokens", Owner, false, Either, true, false),
    op("host.token_add", Owner, true, Either, true, false),
    op("host.token_remove", Owner, true, Either, true, false),
    op("host.audit", Owner, false, Either, true, false),
];

/// The host's push topics and the lowest role each needs. `host.state` comes from the core (on every change and at
/// least every 5 s); the others from the host backend.
pub const HOST_TOPICS: &[(&str, Role)] = &[
    ("host.state", Viewer),
    ("host.tasks", Viewer),
    ("host.log.game", Viewer),
    ("host.log.kiln", Viewer),
    ("host.log.manager", Owner),
];

/// Kiln.Admin's ops a viewer may call (section 5). Everything else is refused to a viewer, also ops this table does
/// not know (a newer Kiln). No `config_list` or `config_get`: a mod's config can hold a webhook URL or an API key, and
/// Kiln.Admin does not redact them.
pub const VIEWER_ADMIN_OPS: &[&str] = &[
    "ping", "status", "admin_info", "players", "save_status", "backup_list", "mods", "log_tail", "world_status",
    "gameplay_status", "network_status", "content_status", "update_list",
];

/// Kiln.Admin's topics a viewer may subscribe to.
pub const VIEWER_ADMIN_TOPICS: &[&str] = &["state", "metrics", "log"];

/// Kiln.Admin's ops an operator may not call (section 5): the admin token, Kilnwarden's owner login, the supervisor,
/// the raw console (they use `command_run`, whose level the relay caps), and Kiln's own file updates (the host layer
/// owns Kiln and mod files: `host.mods_*`, `host.update`).
pub const OPERATOR_DENIED_ADMIN_OPS: &[&str] = &[
    "admin_token_rotate", "login_mint", "login_redeem", "supervisor_set", "command", "update_stage", "update_remove",
    "update_rollback", "update_cancel", "backup_delete",
];

pub fn host_op(name: &str) -> Option<&'static HostOp> {
    HOST_OPS.iter().find(|o| o.name == name)
}

pub fn is_host_name(name: &str) -> bool {
    name.starts_with("host.")
}

/// May `role` call `op` at all (the op-level check; [`may_call_with`] adds the argument rules)? A `host.*` name the
/// table does not know is nobody's (it answers `unknown_op`).
pub fn may_call(role: Role, op: &str) -> bool {
    if is_host_name(op) {
        return host_op(op).is_some_and(|o| role >= o.role && !(o.writes && role == Role::Viewer));
    }
    match role {
        Role::Owner => true,
        Role::Operator => !OPERATOR_DENIED_ADMIN_OPS.contains(&op),
        Role::Viewer => VIEWER_ADMIN_OPS.contains(&op),
    }
}

/// [`may_call`] with the rules that look at the arguments: `host.logs` follows the `logs` area's rule ([`may_read`]:
/// game and kiln for everyone, run for operators, the manager's for the owner; any other `file` is nobody's), and any
/// role may set its own login's verifier.
pub fn may_call_with(role: Role, user: &str, op: &str, args: &serde_json::Map<String, serde_json::Value>) -> bool {
    match op {
        "host.logs" => match args.get("file") {
            None => may_call(role, op),
            Some(serde_json::Value::String(f)) if LOG_FOLDERS.contains(&f.as_str()) => may_call(role, op) && may_read(role, Area::Logs, Some(f)),
            Some(_) => false,
        },
        "host.user_set_verifier" if args.get("name").and_then(|v| v.as_str()) == Some(user) => true,
        _ => may_call(role, op),
    }
}

pub fn may_subscribe(role: Role, topic: &str) -> bool {
    if is_host_name(topic) {
        return HOST_TOPICS.iter().any(|(t, r)| *t == topic && role >= *r);
    }
    match role {
        Role::Owner | Role::Operator => true,
        Role::Viewer => VIEWER_ADMIN_TOPICS.contains(&topic),
    }
}

/// `ready.ops` for a role: the host ops it may call, then Kiln.Admin's (`admin_ops`, from Kiln.Admin's own `ready`,
/// while the game is up). `host.user_set_verifier` is listed for everyone: their own login's.
pub fn ready_ops(role: Role, admin_ops: &[String]) -> Vec<String> {
    let mut ops: Vec<String> = HOST_OPS
        .iter()
        .filter(|o| may_call(role, o.name) || o.name == "host.user_set_verifier")
        .map(|o| o.name.to_string())
        .collect();
    ops.extend(admin_ops.iter().filter(|o| !is_host_name(o) && may_call(role, o)).cloned());
    ops
}

/// `ready.topics` for a role: the host topics it may have, then Kiln.Admin's.
pub fn ready_topics(role: Role, admin_topics: &[String]) -> Vec<String> {
    let mut topics: Vec<String> = HOST_TOPICS.iter().filter(|(t, _)| may_subscribe(role, t)).map(|(t, _)| t.to_string()).collect();
    topics.extend(admin_topics.iter().filter(|t| !is_host_name(t) && may_subscribe(role, t)).cloned());
    topics
}

// ---------------------------------------------------------------------------------------------------------------
// File areas (section 6)

/// A named file area. Clients name an area and a relative path, never a host path.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Area {
    Mods,
    Config,
    Saves,
    Backups,
    /// The first path part names the log folder: `game`, `kiln`, `manager` or `run`.
    Logs,
}

impl Area {
    pub fn parse(s: &str) -> Option<Area> {
        match s {
            "mods" => Some(Area::Mods),
            "config" => Some(Area::Config),
            "saves" => Some(Area::Saves),
            "backups" => Some(Area::Backups),
            "logs" => Some(Area::Logs),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Area::Mods => "mods",
            Area::Config => "config",
            Area::Saves => "saves",
            Area::Backups => "backups",
            Area::Logs => "logs",
        }
    }
}

/// Log folders inside the `logs` area.
pub const LOG_FOLDERS: &[&str] = &["game", "kiln", "manager", "run"];

/// May `role` download from `area` (`sub`: the log folder for `logs`)? Viewer: the game's and Kiln's logs. Operator:
/// configs, saves, backups and the logs but the manager's. Owner: everything, the mod folders included.
pub fn may_read(role: Role, area: Area, sub: Option<&str>) -> bool {
    match area {
        Area::Logs => match sub {
            Some("game") | Some("kiln") => true,
            Some("manager") => role == Role::Owner,
            _ => role >= Role::Operator,
        },
        Area::Config | Area::Saves | Area::Backups => role >= Role::Operator,
        Area::Mods => role == Role::Owner,
    }
}

// ---------------------------------------------------------------------------------------------------------------
// WebSocket opening (section 2.3)

/// `hello.host`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HelloHost {
    /// `docker`, `kilnctl` (or `stub` in tests).
    pub kind: String,
    /// `up` or `down`.
    pub game: String,
}

/// The first frame on `/v1/kap`: `hello{proto: "kap/1", kiln, admin, server{id, name}, host{kind, game}}`. No
/// `nonce` and no `auth`: the socket is already signed in.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct WsHello {
    /// `"hello"`.
    pub t: String,
    pub proto: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kiln: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub admin: Option<String>,
    #[serde(default)]
    pub server: ServerIdent,
    pub host: HelloHost,
}

/// The second: `ready{session, ops, topics, limits, restart, role, user}`, filtered by role. `session` is this
/// socket's id (not the bearer). `restart` is Kiln.Admin's while the game is up.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct WsReady {
    /// `"ready"`.
    pub t: String,
    pub session: String,
    pub ops: Vec<String>,
    pub topics: Vec<String>,
    #[serde(default)]
    pub limits: Limits,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub restart: Option<serde_json::Value>,
    pub role: Role,
    pub user: String,
}

// ---------------------------------------------------------------------------------------------------------------
// The key pin (section 4)

/// `sha256//<base64>` of a SubjectPublicKeyInfo (DER): curl's `--pinnedpubkey` form.
pub fn pin_of_spki(spki_der: &[u8]) -> String {
    use base64::Engine;
    use sha2::Digest;
    format!("sha256//{}", base64::engine::general_purpose::STANDARD.encode(sha2::Sha256::digest(spki_der)))
}

/// The pin of an X.509 certificate (DER): its SubjectPublicKeyInfo's. `None` when the bytes are not a certificate.
pub fn pin_of_cert(cert_der: &[u8]) -> Option<String> {
    spki_of_cert(cert_der).map(pin_of_spki)
}

/// The SubjectPublicKeyInfo (DER, tag and length included) inside a certificate:
/// `Certificate ::= SEQUENCE { tbsCertificate SEQUENCE { [0] version?, serialNumber, signature, issuer, validity,
/// subject, subjectPublicKeyInfo, ... }, ... }`.
pub fn spki_of_cert(cert_der: &[u8]) -> Option<&[u8]> {
    let (tag, cert, _, _) = der_tlv(cert_der)?;
    if tag != 0x30 {
        return None;
    }
    let (tag, tbs, _, _) = der_tlv(cert)?;
    if tag != 0x30 {
        return None;
    }
    let mut rest = tbs;
    let (tag, _, _, after) = der_tlv(rest)?;
    if tag == 0xa0 {
        rest = after;
    }
    // serialNumber, signature, issuer, validity, subject
    for want in [0x02u8, 0x30, 0x30, 0x30, 0x30] {
        let (tag, _, _, after) = der_tlv(rest)?;
        if tag != want {
            return None;
        }
        rest = after;
    }
    let (tag, _, whole, _) = der_tlv(rest)?;
    (tag == 0x30).then_some(whole)
}

/// One DER element: (tag, contents, the whole element, what follows). Single-byte tags and definite lengths only (all
/// a certificate's outer structure uses).
fn der_tlv(b: &[u8]) -> Option<(u8, &[u8], &[u8], &[u8])> {
    let tag = *b.first()?;
    if tag & 0x1f == 0x1f {
        return None;
    }
    let first = *b.get(1)? as usize;
    let (len, head) = if first < 0x80 {
        (first, 2)
    } else {
        let n = first & 0x7f;
        if n == 0 || n > 4 {
            return None;
        }
        let mut len = 0usize;
        for i in 0..n {
            len = (len << 8) | *b.get(2 + i)? as usize;
        }
        (len, 2 + n)
    };
    let end = head.checked_add(len)?;
    if end > b.len() {
        return None;
    }
    Some((tag, &b[head..end], &b[..end], &b[end..]))
}

// ---------------------------------------------------------------------------------------------------------------
// Small helpers both sides use

/// Lower-case hex.
pub fn hex(bytes: &[u8]) -> String {
    crate::hash::hex(bytes)
}

/// Hex (either case) to bytes; `None` for odd lengths or other characters.
pub fn unhex(s: &str) -> Option<Vec<u8>> {
    let b = s.as_bytes();
    if b.len() % 2 != 0 {
        return None;
    }
    let digit = |c: u8| match c {
        b'0'..=b'9' => Some(c - b'0'),
        b'a'..=b'f' => Some(c - b'a' + 10),
        b'A'..=b'F' => Some(c - b'A' + 10),
        _ => None,
    };
    b.chunks(2).map(|p| Some(digit(p[0])? << 4 | digit(p[1])?)).collect()
}

/// Equal in time that depends only on the lengths.
pub fn ct_eq(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut d = 0u8;
    for (x, y) in a.iter().zip(b) {
        d |= x ^ y;
    }
    std::hint::black_box(d) == 0
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn kdf_canonical_and_floor() {
        let k = Kdf::default();
        assert_eq!(k.canonical_json(), r#"{"alg":"argon2id","m":65536,"p":1,"t":3}"#);
        assert!(k.check().is_ok());
        for weak in [Kdf { m: 65535, ..Kdf::default() }, Kdf { t: 2, ..Kdf::default() }, Kdf { p: 0, ..Kdf::default() },
                     Kdf { alg: "argon2i".into(), ..Kdf::default() }] {
            assert!(weak.check().is_err(), "{weak:?}");
        }
        for huge in [Kdf { m: KDF_MAX_M + 1, ..Kdf::default() }, Kdf { t: 65, ..Kdf::default() }, Kdf { p: 17, ..Kdf::default() }] {
            assert!(huge.check().is_err(), "{huge:?}");
        }
    }

    #[test]
    fn role_tables() {
        // viewer: read-only host ops and the allowlist
        assert!(may_call(Role::Viewer, "host.status"));
        assert!(may_call(Role::Viewer, "host.logs"));
        assert!(!may_call(Role::Viewer, "host.stop"));
        assert!(!may_call(Role::Viewer, "host.mods_add"));
        assert!(may_call(Role::Viewer, "players"));
        assert!(!may_call(Role::Viewer, "server_restart"));
        assert!(!may_call(Role::Viewer, "some_future_op"));
        // mod configs can hold secrets: viewers read neither the list nor a file
        assert!(!may_call(Role::Viewer, "config_list"));
        assert!(!may_call(Role::Viewer, "config_get"));
        assert!(may_call(Role::Operator, "config_get"));
        // operator: all but the denylist and the owner's host ops
        assert!(may_call(Role::Operator, "host.stop"));
        assert!(may_call(Role::Operator, "server_restart"));
        assert!(may_call(Role::Operator, "some_future_op"));
        // Kiln.Admin's backups follow the host's: an operator restores, only the owner deletes
        assert!(may_call(Role::Operator, "backup_restore"));
        assert!(!may_call(Role::Operator, "backup_delete"));
        for denied in OPERATOR_DENIED_ADMIN_OPS {
            assert!(!may_call(Role::Operator, denied), "{denied}");
            assert!(may_call(Role::Owner, denied), "{denied}");
        }
        for owners in ["host.users", "host.user_add", "host.tokens", "host.token_add", "host.audit", "host.backup_delete"] {
            assert!(!may_call(Role::Operator, owners), "{owners}");
            assert!(may_call(Role::Owner, owners), "{owners}");
        }
        assert!(!may_call(Role::Owner, "host.no_such_op"));
        // argument rules
        let mut args = serde_json::Map::new();
        args.insert("file".into(), "manager".into());
        assert!(!may_call_with(Role::Operator, "op", "host.logs", &args));
        assert!(may_call_with(Role::Owner, "boss", "host.logs", &args));
        args.insert("file".into(), "game".into());
        assert!(may_call_with(Role::Viewer, "v", "host.logs", &args));
        // the run log as the `logs` area has it: operators; another spelling is nobody's
        args.insert("file".into(), "run".into());
        assert!(!may_call_with(Role::Viewer, "v", "host.logs", &args));
        assert!(may_call_with(Role::Operator, "o", "host.logs", &args));
        for odd in [json!("Manager"), json!(" manager"), json!("../manager"), json!(["manager"]), json!(1)] {
            args.insert("file".into(), odd.clone());
            assert!(!may_call_with(Role::Viewer, "v", "host.logs", &args), "{odd}");
            assert!(!may_call_with(Role::Owner, "o", "host.logs", &args), "{odd}");
        }
        assert!(may_call_with(Role::Viewer, "v", "host.logs", &serde_json::Map::new()), "no file: the game's");
        let mut me = serde_json::Map::new();
        me.insert("name".into(), "v".into());
        assert!(may_call_with(Role::Viewer, "v", "host.user_set_verifier", &me));
        assert!(!may_call_with(Role::Viewer, "w", "host.user_set_verifier", &me));
        // topics
        assert!(may_subscribe(Role::Viewer, "host.state"));
        assert!(!may_subscribe(Role::Viewer, "host.log.manager"));
        assert!(may_subscribe(Role::Viewer, "metrics"));
        assert!(!may_subscribe(Role::Viewer, "chat"));
        assert!(may_subscribe(Role::Operator, "chat"));
        // every write op is refused to a viewer, whatever its row says
        for o in HOST_OPS.iter().filter(|o| o.writes) {
            assert!(!may_call(Role::Viewer, o.name), "{}", o.name);
        }
    }

    #[test]
    fn ready_lists_filter_by_role() {
        let admin: Vec<String> = ["ping", "players", "server_restart", "admin_token_rotate", "host.fake"].iter().map(|s| s.to_string()).collect();
        let v = ready_ops(Role::Viewer, &admin);
        assert!(v.contains(&"host.status".into()) && v.contains(&"players".into()) && v.contains(&"host.user_set_verifier".into()));
        assert!(!v.contains(&"server_restart".into()) && !v.contains(&"host.stop".into()) && !v.contains(&"host.fake".into()));
        let o = ready_ops(Role::Operator, &admin);
        assert!(o.contains(&"server_restart".into()) && o.contains(&"host.stop".into()));
        assert!(!o.contains(&"admin_token_rotate".into()) && !o.contains(&"host.users".into()));
        let w = ready_ops(Role::Owner, &admin);
        assert!(w.contains(&"admin_token_rotate".into()) && w.contains(&"host.audit".into()));
        let t = ready_topics(Role::Viewer, &["state".into(), "chat".into()]);
        assert_eq!(t, vec!["host.state", "host.tasks", "host.log.game", "host.log.kiln", "state"]);
    }

    #[test]
    fn areas() {
        assert!(may_read(Role::Viewer, Area::Logs, Some("game")));
        assert!(!may_read(Role::Viewer, Area::Logs, Some("manager")));
        assert!(!may_read(Role::Viewer, Area::Logs, Some("run")));
        assert!(may_read(Role::Operator, Area::Logs, Some("run")));
        assert!(!may_read(Role::Operator, Area::Logs, Some("manager")));
        assert!(!may_read(Role::Viewer, Area::Backups, None));
        assert!(may_read(Role::Operator, Area::Saves, None));
        assert!(!may_read(Role::Operator, Area::Mods, None));
        assert!(may_read(Role::Owner, Area::Mods, None));
    }

    #[test]
    fn names_and_hex() {
        assert!(valid_user_name("owner") && valid_user_name("ann.b_c-1"));
        assert!(!valid_user_name("") && !valid_user_name(".x") && !valid_user_name("a b") && !valid_user_name(&"a".repeat(65)));
        assert_eq!(unhex("00ffA0"), Some(vec![0, 255, 160]));
        assert_eq!(unhex("0"), None);
        assert_eq!(unhex("zz"), None);
        assert!(ct_eq(b"abc", b"abc") && !ct_eq(b"abc", b"abd") && !ct_eq(b"ab", b"abc"));
        assert!(check_password_rules("elevenchars").is_err());
        assert!(check_password_rules("twelve chars").is_ok());
    }

    #[test]
    fn der_walker_refuses_garbage() {
        assert_eq!(spki_of_cert(b""), None);
        assert_eq!(spki_of_cert(&[0x30, 0x82, 0xff]), None);
        assert_eq!(spki_of_cert(&[0x30, 0x03, 0x02, 0x01, 0x00]), None);
    }

    #[test]
    fn http_statuses() {
        assert_eq!(http_status(code::AUTH_FAILED), 401);
        assert_eq!(http_status(code::RATE_LIMITED), 429);
        assert_eq!(http_status(code::DISK_FULL), 507);
        assert_eq!(http_status(code::GAME_DOWN), 503);
        assert_eq!(http_status("whatever"), 500);
    }
}
