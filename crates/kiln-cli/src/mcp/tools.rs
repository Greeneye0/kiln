// SPDX-License-Identifier: MIT
//! The tool list: names, descriptions, JSON schemas, annotations, and which run only locally.

use serde_json::{Value, json};

pub struct ToolDef {
    pub name: &'static str,
    pub title: &'static str,
    pub description: &'static str,
    pub schema: Value,
    /// Only `kiln mcp` over stdio lists and runs it; the HTTP server never does.
    pub local: bool,
    pub read_only: bool,
    pub destructive: bool,
}

fn obj(props: Value, required: &[&str]) -> Value {
    json!({"type": "object", "properties": props, "required": required, "additionalProperties": false})
}

fn st(desc: &str) -> Value {
    json!({"type": "string", "description": desc})
}

fn st_max(desc: &str, max: usize) -> Value {
    json!({"type": "string", "description": desc, "maxLength": max})
}

fn int(desc: &str, min: u64, max: u64) -> Value {
    json!({"type": "integer", "description": desc, "minimum": min, "maximum": max})
}

fn boolean(desc: &str) -> Value {
    json!({"type": "boolean", "description": desc})
}

fn en(desc: &str, values: &[&str]) -> Value {
    json!({"type": "string", "description": desc, "enum": values})
}

fn arr(desc: &str) -> Value {
    json!({"type": "array", "items": {"type": "string", "maxLength": 1024}, "maxItems": 64, "description": desc})
}

pub fn all() -> Vec<ToolDef> {
    let k = |name, title, description, schema| ToolDef { name, title, description, schema, local: false, read_only: true, destructive: false };
    let l = |name, title, description, schema, read_only, destructive| ToolDef { name, title, description, schema, local: true, read_only, destructive };
    vec![
        k("kiln_search", "Search the Kiln docs",
          "Ranked snippets from the Kiln wiki, the docs and the agent skill's references for a question or keywords, each with its link. Use it first for how-to questions; kiln_api for an exact type or member.",
          obj(json!({"query": st_max("The question or keywords, e.g. \"hot reload a mod\", \"visual override transmog\", \"floating damage numbers\", or \"data pack loot table\".", 300),
                     "source": en("Only one source (default all).", &["all", "wiki", "docs", "skill"]),
                     "limit": int("Results (default 6).", 1, 15)}), &["query"])),
        k("kiln_api", "Look up a Kiln API",
          "One type or member of the Kiln mod API: its signature, summary, the mod API and Kiln release that added it, whether it is experimental, the capability rows it needs, its KilnServices entry and doc links. Never write a signature from memory: look it up.",
          obj(json!({"name": st_max("A type (Visuals, ActionSpeed), a member (Visuals.Set, UiCharacterPreview.Rotation, Abilities.CauseOf) or a member name alone (SetDefault).", 300)}), &["name"])),
        k("kiln_api_list", "List a Kiln service's API",
          "The types of a service or assembly (Combat, Kiln.Items, Visuals, Blocks) with one line each, or the members of one type (ActionSpeed) with signatures.",
          obj(json!({"of": st_max("A KilnServices entry or assembly (Combat, Kiln.Items, Visuals) or a type name.", 300),
                     "filter": st_max("Only names or summaries containing this.", 300),
                     "limit": int("Lines (default 80).", 1, 400), "offset": int("Skip this many (paging).", 0, 100000)}), &["of"])),
        k("kiln_capabilities", "Kiln capability rows",
          "Capability rows (what works in a Kiln process and why not): one row's meaning, who reports it and its state on the last checked build; rows by prefix or words; or a reason code's meaning and fix. No arguments: the reason codes and how a mod checks a row.",
          obj(json!({"name": st_max("A row name, e.g. combat.action_speed, visuals.equipment, ui.backpack_scroll, or kiln.items.", 96),
                     "query": st_max("A prefix (combat., crafting., ui., visuals.) or words (e.g. transmog, damage numbers, backpack scroll, hit cause, gem attribution).", 300),
                     "reason": en("A reason code to explain.", &["none", "symbol-missing", "service-missing", "service-older", "wrong-side", "needs-kiln-client", "policy", "faulted", "offline", "session", "unknown", "conflict", "not-applicable", "reserved"]),
                     "limit": int("Rows (default 30).", 1, 200)}), &[])),
        k("kiln_schema", "Kiln file schemas",
          "The JSON schemas of the files a mod writes: kiln.mod.json, JSON blocks, data packs, registries (registry/items ...), native.json, modpacks and others. No name: the list. A name: a summary of its properties; `pointer` for one part; `full` for the whole schema.",
          obj(json!({"name": st_max("kiln.mod.json, manifest, blocks, content, registry/items, a kind or a schema file name.", 200),
                     "pointer": st_max("A JSON pointer into the schema: /properties/side, /$defs/<name>.", 300),
                     "full": boolean("The whole schema as JSON (cut at 48 KB).")}), &[])),
        k("kiln_validate", "Validate a Kiln file",
          "Checks a pasted kiln.mod.json, block file or data pack against its schema and the Kiln linter's rules for the file itself (the same reader rules Kiln uses). Nothing is run or saved; the text is checked alone (files it names and the mod's code are not). At most 64 KiB.",
          obj(json!({"text": st_max("The file's content.", 65536),
                     "file_name": st_max("Its name as in the mod folder, which picks the schema: kiln.mod.json, content/loot.json, blocks/spells.json.", 200),
                     "kind": en("Instead of file_name.", &["manifest", "native", "content", "blocks", "quests", "skills", "mod-values", "assets", "cook", "physics", "player-states", "modpack", "programs"])}), &["text"])),
        k("kiln_versions", "Kiln versions and mod API",
          "Kiln releases with their mod API, date and channel; one release's details; or which releases a manifest's `apiVersion` or `kiln` dependency range accepts.",
          obj(json!({"version": st_max("A release: 0.2.0-dev.31.30, dev.31.30, 31.30 or latest.", 100),
                     "apiVersion": st_max("A manifest's apiVersion, e.g. 0.2.28 or >=0.2.20 <0.3.", 100),
                     "kiln": st_max("A `kiln` dependency range, e.g. >=0.2.0-dev.31.22.", 100),
                     "limit": int("Releases listed (default 12).", 1, 100)}), &[])),
        k("kiln_examples", "Kiln code examples",
          "Code for a topic from the sample mods (they build with every release) and the guides' snippets, with links.",
          obj(json!({"topic": st_max("What the code should do: \"spawn a creature\", \"transmog visual override\", \"floating damage numbers\", or \"data pack recipe\".", 300),
                     "language": en("Only this language.", &["csharp", "json", "xml", "sh", "c", "cpp"]),
                     "samples_only": boolean("Only the sample mods' files."),
                     "limit": int("Examples (default 3).", 1, 8)}), &["topic"])),
        k("kiln_release_notes", "Kiln release notes",
          "The release notes of one Kiln release (default the newest).",
          obj(json!({"version": st_max("0.2.0-dev.31.30, dev.31.30, 31.30 or latest.", 100),
                     "max_chars": int("Cut after this many characters (default 16000).", 500, 60000)}), &[])),
        k("kiln_known_issues", "Known Kiln problems",
          "Known problems players and modders hit, with their fixes (the launcher's known-problems list), and where the API's limits are written.",
          obj(json!({"query": st_max("Words or an id to filter by.", 300), "os": en("Only problems on this system.", &["windows", "linux", "deck"])}), &[])),
        k("kiln_explain_log", "Explain a kiln.log",
          "Findings in a pasted kiln.log: the boot, .NET host / OptiScaler Wine dbghelp.dll or hotkey errors, mods that did not load and why (a member the runtime lacks, apiVersion, the kiln range, a capability), non-NTFS / stale mods.json diagnostics, faults, hook overlaps, native KILN_NATIVE_INIT_UNSUPPORTED, error lines, each with the fix. Quotes are short and redacted. At most 256 KiB.",
          obj(json!({"log": st_max("The text of kiln.log (or its last boot).", 262144)}), &["log"])),
        k("kiln_request_api", "Draft a Kiln API request",
          "Drafts a request for an API, event, field, or block Kiln lacks rather than building a workaround: title, body, a prefilled https://github.com/frostdev-ops/kiln/issues/new link (https://github.com/frostdev-ops/kiln/issues), and the Discord #mod-dev channel (https://frostdev.io/kiln/discord). It never posts anything: strongly suggest reaching out to the Kiln team and show the draft to the user.",
          obj(json!({"goal": st_max("What the mod is trying to do.", 4000), "looked_for": st_max("The APIs or docs you checked.", 4000),
                     "wanted_call": st_max("The call you would like to make (a short C# sketch).", 4000), "title": st_max("An issue title (default from the goal).", 200),
                     "mod_id": st_max("The mod's id.", 200), "kiln_version": st_max("The Kiln version in use.", 100), "side": en("Where it runs.", &["server", "client", "both"])}), &["goal"])),
        // ---- local (stdio) only
        l("kiln_new", "Create a Kiln mod", "Creates a mod project from a Kiln template (`kiln new <template> <name>`). `list: true` lists the templates.",
          obj(json!({"template": st("Template: mod, items, datapack, spell, ... (kiln_new with list: true shows them)."), "name": st("Project name (folder and assembly)."),
                     "dir": st("Output folder (default ./<name>)."), "server": st("Server or game folder for deploys (KilnServer)."), "set": arr("Template options, OPTION=VALUE."),
                     "list": boolean("List the templates instead.")}), &[]), false, false),
        l("kiln_build", "Build a Kiln mod", "Builds a mod project (`kiln build`: dotnet build or CMake; cooks first when a recipe is out of date).",
          obj(json!({"project": st("A .csproj, a native mod folder, or a folder holding one (default: the current folder)."), "configuration": en("Debug (default) or Release.", &["Debug", "Release"]),
                     "no_cook": boolean("Do not run the cook first.")}), &[]), false, false),
        l("kiln_lint", "Lint Kiln mod files", "Lints mod files and folders with the Kiln linter (`kiln lint`), with the game-data catalog when there is one.",
          obj(json!({"paths": arr("Files or mod folders (default: the current folder)."), "min_severity": en("Drop findings below this.", &["error", "warning", "info", "hint"]),
                     "off": arr("Rule codes to turn off, e.g. KL203.")}), &[]), true, false),
        l("kiln_test", "Run a mod's in-server tests", "Runs a mod's [KilnTest] methods in the running local server (`kiln test`) and returns the report.",
          obj(json!({"mod": st("Mod id (default: the project's)."), "filter": st("Only tests whose name contains this."), "exact": st("Exactly this test."),
                     "server": st("Server folder, lab name or instance id."), "timeout": int("Seconds (default 300).", 5, 1800)}), &[]), false, false),
        l("kiln_deploy", "Deploy a Kiln mod", "Copies the built mod into a local test server's kiln/mods (`kiln deploy`), and hot-reloads it there (default). Never a server players use.",
          obj(json!({"project": st("The project (default: the current folder)."), "server": st("Server folder, lab name or instance id."), "reload": boolean("Hot-reload it afterwards (default true)."),
                     "configuration": en("Debug or Release.", &["Debug", "Release"])}), &[]), false, true),
        l("kiln_reload", "Hot-reload a Kiln mod", "Hot-reloads a mod in the running local server (`kiln reload`).",
          obj(json!({"mod": st("Mod id (default: the project's)."), "server": st("Server folder, lab name or instance id.")}), &[]), false, false),
        l("kiln_refresh_metadata", "Refresh Installed Mods details",
          "Re-read a mod's manifest or all manifests on a running local host. Reports changed, unchanged, failed and missing ids without reloading code.",
          {
              let mut schema = obj(json!({"mod": st("One mod id."), "all": {"type":"boolean", "const":true, "description":"Refresh every mod with a manifest."},
                                         "server": st("Game or server folder, lab name or instance id.")}), &[]);
              schema["oneOf"] = json!([{"required":["mod"]},{"required":["all"]}]);
              schema
          }, false, false),
        l("kiln_logs", "Read kiln.log", "The last lines of a local server's kiln.log (`kiln logs`), filtered by mod, level and text. Never follows.",
          obj(json!({"server": st("Server folder, lab name or instance id."), "mod": st("Only this mod's lines."), "level": en("Lowest level.", &["D", "I", "W", "E"]),
                     "lines": int("How many of the last lines (default 100).", 1, 2000), "grep": st("Only lines containing this text."),
                     "file": en("Which log (default kiln).", &["kiln", "proxy", "mods", "game"])}), &[]), true, false),
        l("kiln_blocks", "What blocks became", "What a server's mods' building blocks became (`kiln blocks list|show`): items, templates, programs, errors.",
          obj(json!({"server": st("Server folder, lab name or instance id."), "mod": st("Only this mod (list)."), "show": st("One block: name or mod:name."),
                     "programs": boolean("With show: print its programs.")}), &[]), true, false),
        l("kiln_catalog_query", "Search the game-data catalog", "Finds game items, templates, perks, buffs ... by name, id or GUID in the local catalog made from the installed game (`kiln catalog search`). Never guess a game id: look it up.",
          obj(json!({"query": st("A name, display name, id or GUID."), "section": st("items, templates, perks, buffs, skills, sequences, ..."),
                     "limit": int("Results (default 20).", 1, 200), "side": en("client or server.", &["client", "server"])}), &["query"]), true, false),
        l("kiln_status", "Kiln install status", "What is installed here: this kiln and its SDK, the Kiln data folder, the game folders found, the server instances and dev labs, and the MCP data in use.",
          obj(json!({}), &[]), true, false),
    ]
}

/// The tools a server lists: every one locally, the knowledge tools over HTTP.
pub fn listed(local: bool) -> Vec<ToolDef> {
    all().into_iter().filter(|t| local || !t.local).collect()
}
