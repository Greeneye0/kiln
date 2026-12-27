# The Kiln MCP server

An MCP server for agents that write Kiln mods: the `kiln` CLI's `kiln mcp`. Hosted at `https://frostdev.io/kiln/mcp`
(Streamable HTTP, no sign-in, the knowledge tools only) and local as `kiln mcp` (stdio, every tool). The answers come from
a data bundle of the release (the API index and history, this skill, the wiki and docs, the schemas, the release notes,
the capability rows); each ends with the Kiln version and mod API of that data. The hosted server serves the newest
release; an older Kiln may lack what an answer names, so compare the version at the end of the answer with yours. Docs: `docs/kiln/modding/mcp.md`.

## Install

| Client | Hosted | Local |
|---|---|---|
| Claude Code | `claude mcp add --transport http kiln https://frostdev.io/kiln/mcp` | `claude mcp add kiln -- kiln mcp` |
| Codex (`~/.codex/config.toml`) | `[mcp_servers.kiln]` `url = "https://frostdev.io/kiln/mcp"` | `[mcp_servers.kiln]` `command = "kiln"`, `args = ["mcp"]` |
| Cursor (`.cursor/mcp.json`) | `{"mcpServers": {"kiln": {"url": "https://frostdev.io/kiln/mcp"}}}` | `{"mcpServers": {"kiln": {"command": "kiln", "args": ["mcp"]}}}` |
| Others | Streamable HTTP at the URL | the command `kiln mcp` over stdio |

Local needs `kiln` from the SDK (`sdk/kiln`, `sdk/kiln.exe`) on PATH. It uses the data bundle next to it
(`kiln-mcp-data-<version>.zip`), else downloads the release's once; `kiln mcp --offline` never downloads, `--data <zip>`
picks one.

## When to use it

- Before writing a call: `kiln_api` for the signature, the mod API that added it and the capability it needs.
- How-to questions and "can a mod ...": `kiln_search`; code: `kiln_examples` (sample mods build with every release).
- Since which release, or whether an update fixes a problem: `kiln_search` with `source: releases`, or
  `kiln_known_issues` with the problem's words. A later release overrules an earlier one.
- Before a build: `kiln_validate` on kiln.mod.json, blocks and data packs; locally `kiln_lint` on the mod folder.
- Something is "unavailable": `kiln_capabilities` with the row's name or the reason code.
- A mod did not load: `kiln_explain_log` on kiln.log (locally `kiln_logs` reads it from the test server).
- An API is missing: `kiln_request_api` drafts the GitHub issue and the #mod-dev post; show it to the user, it posts nothing.

## Knowledge tools (hosted and local)

| Tool | Arguments | Gives |
|---|---|---|
| `kiln_search` | `query`, `source` (all, wiki, docs, skill, releases), `limit` | ranked snippets with links, then release note lines |
| `kiln_api` | `name`: `ActionSpeed`, `ActionSpeed.SetDefault`, `Content.Buffs.GetSlotBudget`, `SetDefault` | signature, summary, mod API and Kiln release, experimental, capability rows, KilnServices, links |
| `kiln_api_list` | `of` (a service, assembly or type), `filter`, `limit`, `offset` | a service's types or a type's members |
| `kiln_capabilities` | `name`, `query` (prefix or words), `reason`, `limit` | rows, reason codes, the fix |
| `kiln_schema` | `name` (kiln.mod.json, blocks, content, registry/items, ...), `pointer`, `full` | a schema's summary or a part |
| `kiln_validate` | `text` (64 KiB at most), `file_name` or `kind` | schema and file-rule findings (the text alone) |
| `kiln_versions` | `version`, `apiVersion`, `kiln`, `limit` | releases, mod API, channel, what a range accepts |
| `kiln_examples` | `topic`, `language`, `samples_only`, `limit` | sample mod files and guide snippets |
| `kiln_release_notes` | `version` (0.2.0-dev.31.30, dev.31.30, 31.30, latest), `max_chars` | one release's notes |
| `kiln_known_issues` | `query`, `os` (windows, linux, deck) | known problems and fixes; with `query`, release note lines too |
| `kiln_explain_log` | `log` (256 KiB at most) | findings with next steps; quotes short and redacted |
| `kiln_request_api` | `goal`, `looked_for`, `wanted_call`, `title`, `mod_id`, `kiln_version`, `side` | a GitHub issue draft, a prefilled link, the #mod-dev alternative |

## Project tools (local only)

They run the `kiln` command of the same name with `--json` on the paths you pass or the project's settings. A local test
server only, never one players use; none starts the game client.

| Tool | Runs |
|---|---|
| `kiln_new` | `kiln new <template> <name>` (`list: true`: the templates) |
| `kiln_build` | `kiln build [project]` |
| `kiln_lint` | `kiln lint [paths]` |
| `kiln_test` | `kiln test [mod] [filter]` (`filter` needs `mod`; also `exact`, `server`, `timeout`) |
| `kiln_deploy` | `kiln deploy [project] --reload` (`reload: false` to skip it) |
| `kiln_reload` | `kiln reload [mod]` |
| `kiln_refresh_metadata` | `kiln refresh-metadata <mod>` or `kiln refresh-metadata --all`. Pass `mod` or `all: true`, with optional `server`. Reads Installed Mods details without reloading code. |
| `kiln_logs` | `kiln logs` (`mod`, `level`, `lines`, `grep`, `file`; never follows) |
| `kiln_blocks` | `kiln blocks list` / `show <name>` |
| `kiln_catalog_query` | `kiln catalog search <query>` |
| `kiln_status` | what is installed: kiln, SDK, data folder, games, server instances, labs |

Also: the prompt `new_kiln_mod` (`idea`, `side`) and the resource `kiln://skill/SKILL.md`.
