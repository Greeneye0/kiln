// SPDX-License-Identifier: MIT
//! The opt-in block of state/mods.json. This historical observation is deliberately separate
//! from package resolution. Do not use it to grant rights or to predict the next boot.
use crate::community_libraries::valid_owner;
use serde::{Deserialize, Deserializer, Serialize};

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct LibraryReport {
    pub format: u32,
    pub api: String,
    pub build: String,
    pub owner: String,
    pub version: String,
    pub side: String,
    pub generation: u64,
    pub truncated: bool,
    pub members: Vec<Member>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Member {
    pub id: String,
    pub kind: String,
    pub direction: String,
    pub stage: String,
    pub role: String,
    pub scope: String,
    pub provider: String,
    pub provider_version: Option<String>,
    pub package_range: Option<String>,
    pub contract_range: Option<String>,
    pub contract_version: Option<String>,
    pub optional: bool,
    pub chain: Vec<String>,
    pub generation: u64,
    pub status: String,
    pub conflict_field: Option<String>,
    pub caller: Option<String>,
    pub execution_owner: String,
    pub last_result: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_call_refusal: Option<CallRefusal>,
    pub calls: u64,
    pub refusals: u64,
    pub cycle: bool,
    pub truncated: bool,
    pub aliases: Vec<String>,
    pub order: Vec<Listener>,
    pub remedy: String,
    pub summary: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct CallRefusal {
    pub reason: String,
    pub caller: String,
    pub omitted: u8,
    pub path: Vec<String>,
}

impl CallRefusal {
    fn valid(&self, target: &str) -> bool {
        let Some((attempted, active)) = self.path.split_last() else { return false };
        if !valid_owner(&self.caller) || attempted != target || self.path.len() > 16 ||
            self.omitted > 17 || self.omitted != 0 && self.path.len() != 16 ||
            active.iter().enumerate().any(|(i, id)| !qualified(id) || active[..i].contains(id))
        { return false; }
        match self.reason.as_str() {
            "Reentrant" => self.omitted != 0 || active.contains(attempted),
            "DepthExceeded" => true,
            _ => false,
        }
    }

    pub fn explanation(&self) -> String {
        let advice = if self.reason == "Reentrant" {
            "Finish the active call before invoking the same member again."
        } else {
            "Shorten the call chain. At most 32 calls can be active at once."
        };
        let prefix = if self.omitted == 0 { String::new() } else { format!("{} earlier calls omitted. ", self.omitted) };
        format!("{} from {}. {prefix}{}. {advice}", self.reason, self.caller, self.path.join(" > "))
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Listener {
    pub position: u32,
    pub owner: String,
    pub version: String,
    pub generation: u64,
    pub member: String,
    pub priority: i32,
    pub before: Vec<String>,
    pub after: Vec<String>,
    #[serde(default, skip_serializing_if = "no_requests")]
    pub unmatched_before: u8,
    #[serde(default, skip_serializing_if = "no_requests")]
    pub unmatched_after: u8,
    pub calls: u64,
    pub status: String,
}

fn no_requests(n: &u8) -> bool { *n == 0 }

// A malformed or future optional block must not hide the enclosing managed state.
pub(crate) fn optional<'de, D: Deserializer<'de>>(de: D) -> Result<Option<LibraryReport>, D::Error> {
    let value = serde_json::Value::deserialize(de)?;
    Ok(serde_json::from_value::<LibraryReport>(value).ok().filter(LibraryReport::valid))
}

fn qualified(id: &str) -> bool {
    id.split_once(':').is_some_and(|(owner, name)| valid_owner(owner)
        && name.len() <= 128 && name.contains('.') && name.split('.').all(|part|
            part.as_bytes().first().is_some_and(u8::is_ascii_lowercase) && part.bytes().all(|b| b.is_ascii_alphanumeric())))
}

fn version(v: &str) -> bool {
    (1..=128).contains(&v.len()) && v.bytes().all(|b| b.is_ascii_alphanumeric() || b".-+_ ^~*!=|><[](),".contains(&b))
}

fn result(s: &str) -> bool {
    matches!(s, "Unavailable" | "Success" | "Rejected" | "Pending" | "UnauthorizedOrigin" | "EffectViolation"
        | "WrongRole" | "WrongThread" | "StaleGeneration" | "Reentrant" | "DepthExceeded" | "InvalidRequest"
        | "InvalidResponse" | "ProviderFault" | "ContractMismatch" | "QueueFull")
}

pub const UNSUPPORTED_REMEDY: &str = "Use a verified runtime that supports this binding.";
pub const UNSUPPORTED_LOCAL_REMEDY: &str =
    "Use matching Kiln components. If mods.community_libraries is disabled in kiln.json, turn it on and restart.";
pub const WITHDRAWN_REMEDY: &str = "The consumer removed its listener. No action is needed.";
pub const REMOVED_FAILED_REMEDY: &str = "The removed listener failed. Correct the handler and reload its owner.";
pub const PROVIDER_FAULT_REMEDY: &str =
    "ProviderFault stopped this member. Check the provider before reloading. Verify the effect before taking further action. Do not replay.";
pub const INVALID_RESPONSE_REMEDY: &str =
    "InvalidResponse stopped this member. Check the provider before reloading. Verify the effect before taking further action. Do not replay.";
pub const PARTIAL_ACTIVE_PREFIX: &str = "One listener is disabled. Another is still active. Fix the handler and reload.";
pub const PARTIAL_REGISTERED_PREFIX: &str = "One listener is disabled. Another is still registered. Fix the handler and reload.";

impl LibraryReport {
    fn valid(&self) -> bool {
        self.format == 1 && valid_owner(&self.owner) && version(&self.api) && version(&self.build)
            && version(&self.version) && matches!(self.side.as_str(), "client" | "server")
            && self.members.len() <= 64 && self.members.iter().all(|m| m.valid(self))
    }

    pub fn matches_header(&self, side: Option<crate::manifest::RunSide>, api: Option<&str>) -> bool {
        let side_ok = side.is_none_or(|s| self.side == match s {
            crate::manifest::RunSide::Client => "client",
            crate::manifest::RunSide::Server => "server",
        });
        let api_ok = api.is_none_or(|a| self.api == a);
        side_ok && api_ok
    }
}

/// Keeps only verified `mods[i].library` blocks whose owner, version, side and API match the enclosing
/// `state/mods.json`. Strips any misplaced, malformed, tampered or unrecognized `library` objects.
pub fn filter_mods_state(state: &mut serde_json::Value) {
    use crate::manifest::RunSide;
    use serde_json::Value;
    fn strip(v: &mut Value) {
        match v {
            Value::Object(o) => {
                o.remove("library");
                o.values_mut().for_each(strip);
            }
            Value::Array(rows) => rows.iter_mut().for_each(strip),
            _ => {}
        }
    }
    let Some(root) = state.as_object_mut() else { return strip(state) };
    root.remove("library");
    let top_side = match root.get("side") {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(s)) if s == "client" => Ok(Some(RunSide::Client)),
        Some(Value::String(s)) if s == "server" => Ok(Some(RunSide::Server)),
        _ => Err(()),
    };
    let top_api = match root.get("api") {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(s)) => Ok(Some(s.clone())),
        _ => Err(()),
    };
    let header_ok = top_side.is_ok() && top_api.is_ok();
    let expected_side = top_side.ok().flatten();
    let expected_api = top_api.ok().flatten();
    for (key, value) in root {
        if key == "mods" && let Some(rows) = value.as_array_mut() {
            for row in rows {
                let valid = header_ok && row.get("library").is_some()
                    && serde_json::from_value::<crate::state::ManagedMod>(row.clone())
                        .is_ok_and(|m| m.library_report()
                            .is_some_and(|r| r.matches_header(expected_side, expected_api.as_deref())));
                let report = row.as_object_mut().and_then(|o| o.remove("library"));
                strip(row);
                if valid && let Some(report) = report { row["library"] = report; }
            }
        } else {
            strip(value);
        }
    }
}

impl Member {
    pub fn is_withdrawn(&self) -> bool {
        self.status == "Unbound" && self.remedy == WITHDRAWN_REMEDY
    }

    pub fn has_partial_failure(&self) -> bool {
        self.remedy.starts_with(PARTIAL_ACTIVE_PREFIX) || self.remedy.starts_with(PARTIAL_REGISTERED_PREFIX)
    }

    pub fn is_issue(&self) -> bool {
        self.cycle || self.last_call_refusal.is_some() || self.has_partial_failure()
            || (!self.is_withdrawn() && !matches!(self.status.as_str(), "Ready" | "Pending"))
    }
    fn valid(&self, package: &LibraryReport) -> bool {
        let importing = self.direction == "uses";
        let field = self.conflict_field.as_deref();
        let edit = field == Some("requiredEdit") && self.status == "Unavailable";
        let pack = field == Some("dataPack");
        if pack && (self.status != "Unavailable" || self.kind != "call" || self.role != "authority") {
            return false;
        }
        let dependency = field == Some("dependency");
        let last = if importing { 1 } else { 0 };
        if dependency {
            if !matches!(self.status.as_str(), "Failed" | "Unavailable") || self.chain.len() <= last + 1
                || self.chain.len() > 16 || self.chain.iter().enumerate().any(|(i, id)| {
                    !crate::manifest::is_mod_id(id) || id.ends_with('\n') || self.chain[..i].contains(id)
                }) { return false; }
        } else if self.chain.len() != last + 1 + usize::from(edit || pack) { return false; }
        let Some((provider, _)) = self.id.split_once(':') else { return false };
        if !qualified(&self.id) || self.provider != provider || !matches!(self.role.as_str(), "authority" | "client")
            || self.scope != "world" || !(importing || self.direction == "provides")
            || self.execution_owner != self.provider && self.execution_owner != package.owner
            || self.caller.as_deref().is_some_and(|s| !valid_owner(s))
            || self.last_result.as_deref().is_some_and(|s| !result(s))
            || self.last_call_refusal.as_ref().is_some_and(|r| self.refusals == 0 || !r.valid(&self.id))
            || self.chain.first() != Some(&package.owner)
            || self.chain.get(last) != Some(&self.provider)
            || (edit || pack) && !valid_owner(&self.chain[last + 1])
            || pack && self.chain[..=last].contains(&self.chain[last + 1])
            || self.package_range.is_some() != importing || self.contract_range.is_some() != importing
            || [&self.package_range, &self.contract_range, &self.provider_version, &self.contract_version]
                .into_iter().flatten().any(|v| !version(v))
            || self.aliases.len() > 8 || self.aliases.iter().any(|a| !qualified(a))
            || self.order.len() > 32 || self.order.iter().enumerate().any(|(i, row)| !row.valid(i))
            || self.conflict_field.as_deref().is_some_and(|s| s.is_empty() || s.len() > 32 || !s.bytes().all(|b| b.is_ascii_alphabetic()))
        { return false; }
        match (self.kind.as_str(), self.stage.as_str()) {
            ("call", "invoke")
            | ("modifier" | "decision", "compose")
            | ("notice", "final")
            | ("function", "observe")
            | ("gameFunction", "dispatch") => {}
            _ => return false,
        }
        // Neither a local state file nor a package may supply prose to a support attachment.
        // Check the exact v1 templates. Unknown templates stay local until the reader supports them.
        let named;
        let advice = match self.status.as_str() {
            "Failed" | "Unavailable" if dependency => {
                named = format!("Check {} and its version, then reload the dependent mods.", self.chain.last().unwrap());
                &named
            }
            "Unavailable" if edit => {
                named = format!("Restore the named edit from {} and check for later overrides.", self.chain[last + 1]);
                &named
            }
            "Unavailable" if pack => {
                named = format!("Restore the verified data pack {} and restart with its matching registry.", self.chain[last + 1]);
                &named
            }
            "Unavailable" if matches!(field, Some("field" | "version")) => "Check the installed registry schema and the staged package. Restart with compatible data.",
            "Pending" if field == Some("restart") => "Restart with a verified registry and a compatible provider.",
            "Pending" if field == Some("worldLoad") => "Load the world again to apply the staged registry revision.",
            "Pending" if field == Some("now") => "Wait for the next authority tick to apply the registry revision.",
            "Unsupported" => UNSUPPORTED_REMEDY,
            "MissingDependency" => "Install a compatible provider and reload the integration.",
            "Ambiguous" => "Remove duplicate providers and select one compatible package.",
            "RangeMismatch" => "Choose a compatible package and contract version.",
            "ContractMismatch" => "Update the consumer or choose a compatible provider.",
            "Pending" => "Wait for installation and verified world readiness.",
            "Disabled" => "Correct the failed handler and reload its owner.",
            "Unbound" => "Reload the consumer with its integration enabled.",
            "Inactive" => "Check the selected side and enabled profile.",
            "Failed" | "Unavailable" => "Check the provider, required mappings and dependent packages.",
            "Ready" if self.cycle => "Order cycle. Using priority and stable ties. Remove a conflicting before or after constraint.",
            "Ready" => "",
            _ => return false,
        };
        let listener_kind = matches!(self.kind.as_str(), "modifier" | "decision" | "notice" | "gameFunction");
        let remedy_ok = self.remedy == advice
            || (self.status == "Unsupported" && field.is_none() && matches!(self.remedy.as_str(),
                UNSUPPORTED_LOCAL_REMEDY | "Use a verified runtime with matching components, enable mods.community_libraries in kiln.json and restart."))
            || (self.status == "Unbound" && importing && field.is_none() && listener_kind
                && matches!(self.remedy.as_str(), WITHDRAWN_REMEDY | REMOVED_FAILED_REMEDY))
            || (self.status == "Unavailable" && field.is_none()
                && matches!(self.remedy.as_str(), PROVIDER_FAULT_REMEDY | INVALID_RESPONSE_REMEDY))
            || (importing && listener_kind && matches!(self.status.as_str(), "Ready" | "Pending") && {
                let prefix = if self.status == "Ready" { PARTIAL_ACTIVE_PREFIX } else { PARTIAL_REGISTERED_PREFIX };
                if advice.is_empty() {
                    self.remedy == prefix
                } else {
                    self.remedy.strip_prefix(prefix).and_then(|s| s.strip_prefix(' ')) == Some(advice)
                }
            });
        if !remedy_ok { return false; }
        let mut note = format!("{} {} {} {}", package.owner, package.version, self.direction, self.id);
        if let (Some(p), Some(c)) = (&self.package_range, &self.contract_range) {
            note.push_str(&format!(" (package {p}, contract {c}). Found {}, contract {}",
                self.provider_version.as_deref().unwrap_or("no provider"), self.contract_version.as_deref().unwrap_or("absent")));
        }
        note.push_str(&format!(". {}/world {}", self.role, self.status));
        if let Some(field) = &self.conflict_field { note.push_str(&format!(". Check {field}")); }
        if dependency { note.push_str(&format!(". The required path is {}", self.chain.join(" > "))); }
        if !self.order.is_empty() {
            note.push_str(". Order ");
            note.push_str(&self.order.iter().map(|row| row.owner.as_str()).collect::<Vec<_>>().join(" > "));
            if self.order.iter().any(|r| r.unmatched_before != 0 || r.unmatched_after != 0) {
                note.push_str(". Some order requests have no matching listener");
            }
        }
        note.push('.');
        if !self.remedy.is_empty() { note.push(' '); note.push_str(&self.remedy); }
        self.summary == note
    }
}

impl Listener {
    fn valid(&self, i: usize) -> bool {
        let edges = |v: &[String], unmatched: u8| v.len() + usize::from(unmatched) <= 8 && v.iter().all(|s| valid_owner(s));
        self.position as usize == i + 1 && valid_owner(&self.owner) && version(&self.version) && qualified(&self.member)
            && edges(&self.before, self.unmatched_before) && edges(&self.after, self.unmatched_after)
            && (result(&self.status) || matches!(self.status.as_str(), "Ready" | "Closing" | "Disabled" | "Stale" | "AcceptedPending"))
    }
}
