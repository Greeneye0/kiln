// SPDX-License-Identifier: MIT
//! The MCP server itself (rmcp's `ServerHandler`): tools, the `new_kiln_mod` prompt and the skill as a resource. One
//! handler serves both transports; `local` decides whether the project tools exist at all.

use super::bundle::Bundle;
use super::{knowledge, local, tools};
use rmcp::model::{
    CallToolRequestParams, CallToolResponse, CallToolResult, ContentBlock, GetPromptRequestParams, GetPromptResponse, GetPromptResult, Implementation,
    ListPromptsResult, ListResourcesResult, ListToolsResult, PaginatedRequestParams, Prompt, PromptArgument, PromptMessage, ReadResourceRequestParams,
    ReadResourceResponse, ReadResourceResult, Resource, ResourceContents, Role, ServerCapabilities, ServerConfig, Tool, ToolAnnotations,
};
use rmcp::service::RequestContext;
use rmcp::{ErrorData, RoleServer, ServerHandler};
use serde_json::Value;
use std::collections::BTreeMap;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, RwLock};
use std::time::Duration;

/// The data the knowledge tools read; swapped whole when a newer bundle is loaded.
pub struct Data {
    bundle: RwLock<Arc<Bundle>>,
}

impl Data {
    pub fn new(b: Bundle) -> Arc<Data> {
        Arc::new(Data { bundle: RwLock::new(Arc::new(b)) })
    }
    pub fn current(&self) -> Arc<Bundle> {
        self.bundle.read().map(|g| g.clone()).unwrap_or_else(|e| e.into_inner().clone())
    }
    pub fn replace(&self, b: Bundle) {
        match self.bundle.write() {
            Ok(mut g) => *g = Arc::new(b),
            Err(e) => *e.into_inner() = Arc::new(b),
        }
    }
}

/// Counts only (the hosted server's log line): never a request's content or its sender.
#[derive(Default)]
pub struct Stats {
    pub requests: AtomicU64,
    pub errors: AtomicU64,
    pub limited: AtomicU64,
    pub tools: Mutex<BTreeMap<String, u64>>,
    pub tool_errors: AtomicU64,
}

impl Stats {
    pub fn take_line(&self) -> Option<String> {
        let r = self.requests.swap(0, Ordering::Relaxed);
        let e = self.errors.swap(0, Ordering::Relaxed);
        let l = self.limited.swap(0, Ordering::Relaxed);
        let te = self.tool_errors.swap(0, Ordering::Relaxed);
        let tools = std::mem::take(&mut *self.tools.lock().unwrap_or_else(|p| p.into_inner()));
        if r == 0 && e == 0 && l == 0 {
            return None;
        }
        let calls: u64 = tools.values().sum();
        let per: Vec<String> = tools.iter().map(|(k, v)| format!("{k} {v}")).collect();
        Some(format!("kiln mcp: last minute: {r} request(s), {calls} tool call(s){}, {te} tool error(s), {e} HTTP error(s), {l} rate-limited",
            if per.is_empty() { String::new() } else { format!(" ({})", per.join(", ")) }))
    }
}

/// A knowledge tool's time budget.
const TOOL_BUDGET: Duration = Duration::from_secs(20);

#[derive(Clone)]
pub struct KilnMcp {
    pub data: Arc<Data>,
    /// stdio: the project tools too. HTTP: never.
    pub local: bool,
    pub stats: Option<Arc<Stats>>,
}

impl KilnMcp {
    fn tool_list(&self) -> Vec<Tool> {
        tools::listed(self.local)
            .into_iter()
            .map(|t| {
                let schema = match t.schema {
                    Value::Object(m) => m,
                    _ => Default::default(),
                };
                Tool::new(t.name, t.description, Arc::new(schema)).with_title(t.title).with_annotations(
                    ToolAnnotations::with_title(t.title).read_only(t.read_only).destructive(t.destructive).idempotent(t.read_only).open_world(false),
                )
            })
            .collect()
    }

    /// Runs one tool: (text, is_error). An unknown name (a project tool over HTTP included) is None.
    pub async fn run_tool(&self, name: &str, args: Value) -> Option<(String, bool)> {
        let def = tools::listed(self.local).into_iter().find(|t| t.name == name)?;
        if let Some(s) = &self.stats {
            *s.tools.lock().unwrap_or_else(|p| p.into_inner()).entry(name.to_string()).or_default() += 1;
        }
        if def.local {
            return Some(local::run(name, &args).await);
        }
        let b = self.data.current();
        let name = name.to_string();
        let job = tokio::task::spawn_blocking(move || knowledge_call(&b, &name, &args));
        Some(match tokio::time::timeout(TOOL_BUDGET, job).await {
            Ok(Ok(Ok(t))) => (t, false),
            Ok(Ok(Err(t))) => (t, true),
            Ok(Err(_)) => ("the tool failed inside (a bug in kiln mcp): try again, or report it".into(), true),
            Err(_) => ("the tool took longer than 20 s: ask a narrower question".into(), true),
        })
    }

    pub fn info(&self) -> ServerConfig {
        let b = self.data.current();
        let mut imp = Implementation::new("kiln", kiln_manage::version());
        imp.title = Some(format!("Kiln modding (data {})", b.meta.kiln));
        imp.description = Some(format!("Tools for agents that write Kiln mods for Enshrouded. Data bundle: Kiln {} (mod API {}).", b.meta.kiln, b.meta.mod_api));
        imp.website_url = Some("https://frostdev.io/kiln/agents".into());
        let mut ins = format!(
            "Kiln modding tools (Enshrouded mods). Data: Kiln {} (mod API {}). Look things up before writing code: kiln_api for any type, member or \
             signature (never from memory), kiln_search for how-to questions, kiln_examples for code, kiln_schema and kiln_validate for kiln.mod.json, \
             blocks and data packs, kiln_capabilities when something is unavailable, kiln_versions for apiVersion and kiln ranges, kiln_explain_log for a \
             kiln.log, kiln_known_issues for a problem a player reports. When Kiln has no API, event, field, or block for what the mod needs, strongly suggest reaching out to the Kiln team rather than \
             building a workaround: draft the request with kiln_request_api (it posts nothing) for https://github.com/frostdev-ops/kiln/issues or ask in \
             Discord #mod-dev (https://frostdev.io/kiln/discord).",
            b.meta.kiln, b.meta.mod_api
        );
        if self.local {
            ins.push_str(" Project tools (kiln_new, kiln_build, kiln_lint, kiln_deploy, kiln_reload, kiln_refresh_metadata, kiln_test, kiln_logs, kiln_blocks, kiln_catalog_query, kiln_status) run the kiln CLI here: use a local test server, never one players use.");
        }
        ServerConfig::new(ServerCapabilities::builder().enable_tools().enable_prompts().enable_resources().build()).with_server_info(imp).with_instructions(ins)
    }
}

pub fn knowledge_call(b: &Bundle, name: &str, a: &Value) -> knowledge::Out {
    match name {
        "kiln_search" => knowledge::search(b, a),
        "kiln_api" => knowledge::api(b, a),
        "kiln_api_list" => knowledge::api_list(b, a),
        "kiln_capabilities" => knowledge::capabilities(b, a),
        "kiln_schema" => knowledge::schema(b, a),
        "kiln_validate" => knowledge::validate(b, a),
        "kiln_versions" => knowledge::versions(b, a),
        "kiln_examples" => knowledge::examples(b, a),
        "kiln_release_notes" => knowledge::release_notes(b, a),
        "kiln_known_issues" => knowledge::known_issues(b, a),
        "kiln_explain_log" => knowledge::explain_log(b, a),
        "kiln_request_api" => knowledge::request_api(b, a),
        _ => Err(format!("no tool {name}")),
    }
}

const SKILL_URI: &str = "kiln://skill/SKILL.md";

fn prompt_text(idea: &str, side: Option<&str>) -> String {
    format!(
        "Plan and build a new Kiln mod for Enshrouded: {idea}\n\n\
         1. Decide `side` ({}) and `clients` (none: vanilla players can join; kiln: players need Kiln; mod: players need this mod). Say why.\n\
         2. Prefer building blocks and data packs over code: kiln_search \"building blocks\" and kiln_examples for the closest sample mod. No GUIDs, no base items.\n\
         3. Look up every type, member and signature with kiln_api before writing it, and the game's names with kiln_catalog_query (locally); never guess.\n\
         4. Check that what the mod needs is available (kiln_capabilities) and degrade when it is not (`Capabilities.Is`, `X.Available`).\n\
         5. Scaffold with `kiln new` (kiln_new), never by hand; validate kiln.mod.json and JSON files (kiln_validate, kiln_lint).\n\
         6. Build and deploy to a local test server (kiln_build, kiln_deploy with reload), read kiln.log (kiln_logs, kiln_explain_log), add [KilnTest] methods (kiln_test).\n\
         7. Report what only a player can see or hear as \"needs a client check\".\n\
         8. If Kiln has no API, event, or field for a part, do not build a workaround or patch game memory: strongly suggest reaching out to the Kiln team via GitHub (https://github.com/frostdev-ops/kiln/issues) or Discord #mod-dev (https://frostdev.io/kiln/discord), and draft a request with kiln_request_api.",
        side.unwrap_or("server, client or both")
    )
}

impl ServerHandler for KilnMcp {
    fn get_info(&self) -> ServerConfig {
        self.info()
    }

    async fn list_tools(&self, _request: Option<PaginatedRequestParams>, _context: RequestContext<RoleServer>) -> Result<ListToolsResult, ErrorData> {
        Ok(ListToolsResult::with_all_items(self.tool_list()))
    }

    fn get_tool(&self, name: &str) -> Option<Tool> {
        self.tool_list().into_iter().find(|t| t.name == name)
    }

    async fn call_tool(&self, request: CallToolRequestParams, _context: RequestContext<RoleServer>) -> Result<CallToolResponse, ErrorData> {
        let args = request.arguments.map(Value::Object).unwrap_or(Value::Object(Default::default()));
        match self.run_tool(&request.name, args).await {
            None => Err(ErrorData::invalid_params(format!("unknown tool: {}", request.name), None)),
            Some((text, is_error)) => {
                if is_error && let Some(s) = &self.stats {
                    s.tool_errors.fetch_add(1, Ordering::Relaxed);
                }
                let content = vec![ContentBlock::text(text)];
                Ok(if is_error { CallToolResult::error(content) } else { CallToolResult::success(content) }.into())
            }
        }
    }

    async fn list_prompts(&self, _request: Option<PaginatedRequestParams>, _context: RequestContext<RoleServer>) -> Result<ListPromptsResult, ErrorData> {
        let mut idea = PromptArgument::new("idea");
        idea.description = Some("What the mod should do.".into());
        idea.required = Some(true);
        let mut side = PromptArgument::new("side");
        side.description = Some("server, client or both, if you know.".into());
        side.required = Some(false);
        Ok(ListPromptsResult::with_all_items(vec![Prompt::new("new_kiln_mod", Some("Plan a new Kiln mod the Kiln way: side and clients, blocks first, look-ups, scaffold, test."), Some(vec![idea, side]))]))
    }

    async fn get_prompt(&self, request: GetPromptRequestParams, _context: RequestContext<RoleServer>) -> Result<GetPromptResponse, ErrorData> {
        if request.name != "new_kiln_mod" {
            return Err(ErrorData::invalid_params(format!("unknown prompt: {}", request.name), None));
        }
        let args = request.arguments.unwrap_or_default();
        let idea = args.get("idea").and_then(Value::as_str).map(|s| super::text::cut(s, 2000)).unwrap_or_else(|| "(describe the mod)".into());
        let side = args.get("side").and_then(Value::as_str).filter(|s| matches!(*s, "server" | "client" | "both"));
        Ok(GetPromptResult::new(vec![PromptMessage::new_text(Role::User, prompt_text(&idea, side))]).with_description("A new Kiln mod").into())
    }

    async fn list_resources(&self, _request: Option<PaginatedRequestParams>, _context: RequestContext<RoleServer>) -> Result<ListResourcesResult, ErrorData> {
        let mut r = Resource::new(SKILL_URI, "kiln-modding SKILL.md").with_description("The Kiln modding agent skill's SKILL.md: workflow, the rules that matter, the checks before done.");
        r.mime_type = Some("text/markdown".into());
        Ok(ListResourcesResult::with_all_items(vec![r]))
    }

    async fn read_resource(&self, request: ReadResourceRequestParams, _context: RequestContext<RoleServer>) -> Result<ReadResourceResponse, ErrorData> {
        if request.uri != SKILL_URI {
            return Err(ErrorData::resource_not_found(format!("no resource {}", request.uri), None));
        }
        let b = self.data.current();
        Ok(ReadResourceResult::new(vec![ResourceContents::text(b.skill_md.clone(), SKILL_URI)]).into())
    }
}
