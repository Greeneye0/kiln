# AI assistants: the launcher's MCP server

The Kiln Launcher can let an AI assistant on the same computer (Claude Code, Claude Desktop, or any other MCP client)
work with Kiln the way its own pages and buttons do: read the status of each game, the mod profiles and library, the logs
and crash reports, what the support report finds, the servers on this PC, the saves and the mod updates; and change them:
add and install mods and packs, change and activate profiles, create, start, stop and update servers and their mods, back
up and restore. It is an MCP server (Model Context Protocol) inside the launcher, off by default, and it runs only while
the launcher is open. Anything that removes or overwrites something, and anything not built on this PC, waits for your
Yes in the launcher.

This is not the modding MCP server (`kiln mcp`, [../modding/mcp.md](../modding/mcp.md)), which answers questions about
Kiln's API for agents that write mods. This one works with the player's own installation.

## Turning it on

Settings > Advanced > AI assistants > **Let AI assistants manage Kiln**. That one switch turns on every tool the launcher
offers; off (the default), nothing listens. While it is on, the group also shows:

- **Access token**: hidden until Show, with Copy and **Rotate**. Rotate makes a new token at once; the old one is refused
  from the next request. Assistants set up with the buttons below need nothing new after a Rotate.
- **Connect an assistant**: **Copy for Claude Code** and **Copy for Claude Desktop** copy the setup to paste.

Switching it off closes the server and forgets the token. The next time it is switched on there is a new token.

## Connecting an assistant

Both buttons set the assistant up to start the launcher's program with `--mcp`. That process opens no window: it relays
the assistant's messages to the open launcher, reading the port and token from the endpoint file each time. The setup
holds no token, and it keeps working after a Rotate or a launcher restart.

**Claude Code** (the button copies this, with the launcher's real path):

```sh
claude mcp add --scope user kiln-launcher -- "C:\Users\you\AppData\Local\Kiln Launcher\kiln-launcher.exe" --mcp
claude mcp add --scope user kiln-launcher -- '/home/you/Applications/Kiln Launcher.AppImage' --mcp
```

**Claude Desktop**: add the copied entry to `claude_desktop_config.json` (Settings > Developer > Edit Config in Claude
Desktop), then restart Claude Desktop:

```json
{
  "mcpServers": {
    "kiln-launcher": {
      "command": "C:\\Users\\you\\AppData\\Local\\Kiln Launcher\\kiln-launcher.exe",
      "args": ["--mcp"]
    }
  }
}
```

**Other MCP clients**: a client that starts a program uses the same command and `--mcp`. A client that speaks Streamable
HTTP can use the address and token instead (they are in the endpoint file below):

```sh
claude mcp add --transport http kiln-launcher http://127.0.0.1:<port>/mcp --header "Authorization: Bearer <token>"
```

That setup holds the token, so it needs updating after a Rotate, and the port can change when it is taken at the next
start.

While the launcher is closed, or the switch is off, every request answers with an error that says so; the assistant
works again as soon as the launcher is open with the switch on.

## What it can do

Every tool calls the same code the launcher's buttons call, behind the same checks (a game that is running, a data folder
being moved, a profile a game has active ...). Long jobs answer with a task id at once; `task_get` follows them. Each answer
is at most 200 KiB as it is sent (the whole MCP message, where the answer's quotes, backslashes and line breaks are escaped
once more). A longer one is shortened as JSON, never cut as text, so it always parses: its biggest lists keep their first
items and its biggest texts their start (only as much as the cap needs), and it says `"truncated": true` with a
`truncation` note (each place shortened as a JSON pointer, `"/"` for the answer itself, how many items, keys or bytes it
had and kept, and the tool or argument that gives the whole data). An error's message and detail fit the same way.
`logs_read` instead reads fewer bytes, so a tail keeps the newest whole lines. Each tool call takes at most 90 seconds (a long job keeps running as a launcher task). Servers: only the ones
on this PC; remote and rented servers are listed but stay in the launcher's own pages.

The **Asks you** column says when the launcher shows its popup first (see [Safety](#safety)); "always" means whatever the
assistant says.

### Reading

| Tool | What it answers |
|---|---|
| `status` | Start here: the launcher (version, data folder), each game (id, folder, build, running, Kiln and its version, the active profile, a Steam update), the servers on this PC, running tasks. With `game_id`: that game's whole status |
| `profiles_list` | The mod profiles |
| `profile_get` | One profile (`profile_id`): its mods in load order, on/off, versions |
| `mods_list` | The mod library, all kinds or one (`kind`), one short entry per mod: kind, id, name, version, authors, folder, size, where it came from, other versions kept, `enabled` and `profiles` (on in a profile active on a game; `enabled` null: in none) and the remembered update state (`update`: state, latest, `pageUrl`; no request, `updates_check` asks). `full: true`: the library's whole entries instead (every version with its manifest and import record) |
| `logs_list` | A game's or local server's logs (`game_id` or `server_id`), and launcher.log |
| `logs_read` | The end of one log as it is on disk: `file` from `logs_list`, `max_bytes` (default 32 KiB, at most 256 KiB; fewer whole lines, with `truncated`, when they would pass the size cap), `lines`, `contains` (lines with that text, case ignored), or `offset` to page. A name outside the game's log folders is refused |
| `crash_reports` | Kiln's crash reports of a game or local server, newest first |
| `diagnose` | What the support report finds (summary, findings, what to do) for a game, a local server, or the launcher and system; `full` adds the whole summary. With the real paths and names: this copy is built without redaction, for this answer only; it is never written or sent (the support report you save or send stays redacted) |
| `doctor_scan` | Kiln Doctor's check of a game (`game_id`), as the Doctor page shows it: findings with their fixes, and the repairs that ran (doctor.md) |
| `servers_list` | The servers the launcher knows |
| `server_status`, `server_mods`, `server_backups` | A local server's state, mods and world backups by `server_id`. `server_status` also reports `pendingMaterials` (`count`, `mods`: `{id, name?, count}`) when loaded mods defined new building or terrain materials during this run that wait for the next start. `server_status` returns `capabilities.counts` with `total`, `ok`, `pending`, `missing`, `failed` (faulted), `otherSide` (wrong side), `notInVersion` (unavailable with reason `reserved`), `other` (unknown state or contradictory claim of availability) and `byReason` (excluding ok and pending). Set `capabilities` to `true` or `"all"` for every row under `capabilities.rows`. A large report can exceed the size cap. Filter with `"not_ok"`, `"missing"`, `"failed"` or `"pending"`. Only `available` with reason `none` counts as ok. `"not_ok"` includes reserved rows and `"missing"` excludes them. A stopped server returns null for `capabilities`. |
| `saves_list` | A game's current save files grouped by where they are (`location`): each Steam account's userdata `remote` folder (`steam-<id>`), the game's local Saved Games folder (`local`; under Proton inside the prefix), Kiln's character records (`kiln-characters`). The game's own rotating copies (`<file>.backup-N`) are only counted (`rotatingBackups`); `include_backups: true` lists them too (`rotatingBackupFiles`) |
| `saves_backups` | A game's save backups (id, when, why, note, files, bytes): what `saves_restore` and `saves_delete` take. `fingerprint` is the kms1 id of the Kiln mod set the start loaded (launch backups), not a hash of the files (each file's sha256 is in the backup's `backup.json`, which a restore checks); none for a start that loaded no Kiln mod (`withoutMods` says why; backups an earlier launcher made then show none too) |
| `package_inspect` | What a `.kiln` or `.kilnpack` file on this PC holds, nothing installed: a pack's mods, those with code, what the Library lacks; `builtHere` and `installAsks` |
| `updates_check` | Newer versions of the installed mods at their sources (GitHub, Nexus Mods), as Check for updates does; nothing is downloaded. `offline`: only what is remembered |
| `task_get` | A launcher task's progress and result (`task_id`, `wait_s` up to 60). A server Start, Stop or Restart's result is a summary: state, Kiln's version, the build check, the boot (errors, profile, plugins and DLL chain counted with the ones that did not load), the mods' load states, the capability counts; `server_status` has the whole status |

### Changing

| Tool | What it does (as which button) | Asks you |
|---|---|---|
| `library_add` | Adds mod folders, zips or `.kiln` files on this PC to the Library and the game's active profile (`game_id`, `paths`), as dropping them on the launcher. A `.kilnpack` goes to `package_install`. A task | always (Kiln keeps no record of which of these were built here) |
| `profile_set_mods` | Changes a profile's mods (`profile_id`, `mods`: each `{id, kind?, version?, enabled?, remove?}`) as the profile page's Save: on/off, another Library version, added from the Library, taken out | no |
| `profile_activate` | Makes a profile the game's active one (`profile_id`, `game_id`), as Activate; refused while the game runs | no |
| `package_install` | Installs a `.kilnpack` (a profile of its own, optionally activated for `game_id`) or a `.kiln` mod (Library and `game_id`'s active profile). A task | always, unless it is a pack built on this PC ([Packages](#packages)); such a pack needs `consent: true` |
| `server_create` | A new server on this PC (`name`, `dir`: a new or empty folder, `port`, `id`), as the new-server wizard: without `port` and `id` the wizard's (the first free port from 15637, an id from the name); SteamCMD downloads its files. A task (its answer names the id and port) | no |
| `server_start`, `server_stop`, `server_restart` | As the server's buttons. A task | no |
| `server_update` | The server's game files through SteamCMD, as Update (a server Steam runs updates itself). A task | no |
| `server_deploy` | Installs or updates Kiln on a stopped server on this PC (`server_id`), as on the Servers page. Set `version` to a bundle's version from the Runtime page. An omitted or empty `version` picks the newest bundle with a server side. A task | no |
| `server_mods_add` | Library mods onto a server (`mods`), as Add from library. A task | when `replace_by_hand` or `changes_characters` is given |
| `server_mods_sync` | Makes a server's mods exactly a list (`mods`, `keep` for mods put there by hand), as a pack's server step; the rest goes into the launcher's backups. A task | when it takes any mod off the server (then it also needs `confirm: true`, as a removal does), and when `skill_costs`, `changes_characters` or `replace_by_hand` is given |
| `server_backup_create` | Backs up a server's world, as Back up now. A task | no |

### Removing or overwriting

Each of these needs `confirm: true` from the assistant (without it the answer is `consent_required` and nothing is asked)
and then your Yes in the launcher.

| Tool | What it does (as which button) |
|---|---|
| `server_remove` | Removes a server from the launcher (`server_id`); `delete_files` also deletes its folder and the world in it |
| `server_backup_restore` | Puts a backup's world back on a server (`server_id`, `name`). A task |
| `saves_restore` | Puts a save backup back for a game (`game_id`, `backup_id`); refused while the game runs |
| `saves_delete` | Deletes a save backup (`game_id`, `backup_id`) |
| `profile_delete` | Deletes a profile (the mods stay in the Library) |
| `library_remove` | Removes a mod version from the Library (`id`, `kind`, `version`, `settings`), past exactly the profiles the popup named; one more since then is a conflict |
| `pack_uninstall` | Uninstalls a Crucible pack's profile |
| `server_mods_remove` | Takes mods off a server into the launcher's backups (`mods`: their folder names; `by_hand`, `skill_costs`). A task |
| `doctor_repair` | With `game_id` and `finding_id`, previews a fresh `doctor` fix and runs only that confirmed plan. The launcher supplies the token. Runtime and Play fixes use their own pages. |
| `doctor_undo` | With `game_id` and `record_id`, previews each restore and checks the saved record, files and chain targets again before Undo. Both Doctor writes require `confirm: true`, the player's Yes, complete names in the popup, the game closed and Steam idle. |

### Packages

A package built on this PC may install with the assistant's word (`consent: true`, once you asked it to); any other one
asks you in the launcher, whatever the assistant says, because it can run code from other people.

- A `.kilnpack` counts as built here when its bytes are exactly those of a version Pack Studio kept (every Publish and
  Build in Pack Studio keeps one in the data folder's `studio/<pack>/versions/`). A pack saved with Save as file keeps
  no such record, so it asks like any other.
- A `.kiln` mod is built by the Kiln SDK, which keeps no record either: every `.kiln` asks, and so does `library_add`.
- What you said yes to is what gets installed: a pack is installed only if its bytes still match the ones checked, and a
  `.kiln` is copied into the launcher's data folder before the popup appears, and that copy is installed.

## What it never does

- Start the game.
- Hand out or use the Nexus Mods account or API key, web panel sign-ins, server passwords, or any secret setting.
- Send raw admin commands to a server.
- Accept a connection from another computer or from a web page.

## Safety

- **Off by default**, one switch, and only while the launcher runs.
- **Files on this PC only.** A path an assistant gives (`library_add`, `package_inspect`, `package_install`,
  `server_create`) is a plain absolute one: no `.` or `..` steps, and on Windows no network share (`\\server\share`),
  device or `\\?\` path (looking at a share would sign in to that server as you). A link is not taken as a package.
- **This computer only.** The server listens on `127.0.0.1`, never on the network. A request whose `Host` header is not
  `127.0.0.1:<port>` or `localhost:<port>` is refused (this blocks DNS rebinding), and so is any request with an
  `Origin` header (a web browser), so a web page cannot reach it.
- **A token on every request** (`Authorization: Bearer <token>`). Without it, or with an old one, the answer is 401.
- **The endpoint file**, `state/mcp-endpoint.json` in the launcher's data folder (Windows
  `%LOCALAPPDATA%\Kiln\state\`, Linux `~/.local/share/kiln/state/`), holds the address, port and token. Only your user
  can read it (on Windows a protected access list with your account alone, on Linux mode 0600; on Linux a file that is
  not yours alone is never read, and a new token replaces it). Switching off deletes it; quitting the launcher keeps it,
  so the next start uses the same port and token. While the launcher is closed, `--mcp` sends the token nowhere (the
  file names the launcher's process; another program listening on that port meanwhile never sees the token). Moving the data folder (or
  switching to another one) takes it along; a folder where the switch is off keeps none.
- **Nothing is hidden from it but credentials**: the assistant runs on your own PC for you, so it sees what the launcher
  shows you, as it is: folders and file paths, your user name, Steam ids, IP addresses, links, and logs as they are on
  disk. Only the values of fields named like passwords, tokens and keys come as `<secret>`. (The support report you save
  or send from Logs or Community is a separate thing and still hides your name, folders, Steam ids and addresses:
  [support-report.md](support-report.md). Nothing the assistant reads is put into a report.)
- **Changes are logged**: every call that changes something is written to launcher.log with its arguments (credentials blanked) and
  outcome; refused connections are logged too, at most once a minute per reason.
- **Removing or overwriting asks you**: the assistant has to pass `confirm: true`, and then the launcher asks you in a
  popup. If you say no, or nobody answers within 2 minutes, nothing happens. Packages not built on this PC, mods added
  from folders and files, a server-mod sync that takes mods off, and the server-mod choices that need a player's yes
  (replacing mods put there by hand, mods that change characters or skill costs) ask you the same way; the assistant's
  word is enough only for packages built on this PC. At most 3 questions wait at once: one more is refused without
  asking (`busy`). A question whose call ends first (the assistant gave up, the switch went off) goes away with it.
- **The popup** (on the desktop and on the Deck) says in your language what would be removed, overwritten or installed
  and from where, which tool asks, how long it waits, and how many more questions wait after it. **No** has the focus,
  so Enter (or the Deck's A) on a question that just appeared says No; Escape, a click beside it and the Deck's B say No
  too. **Yes** never has the first focus and only works once the question has been on screen for a second. A question
  open while the launcher's page reloads shows again. A question asked while the launcher is hidden in the tray,
  minimised or behind the game is also a desktop notification (with Settings' desktop notifications on; a click brings
  the launcher forward), and the popup shows when you open it, if its time is not up yet. Bidirectional-text control
  characters are taken out of names and paths, so a file name cannot show its letters in another order.

Anything running as your user on this computer can read the endpoint file, as it can read the rest of your files; the
token keeps out other users of the computer and web pages, not programs you run yourself.

## For developers

The server is `launcher/src-tauri/src/mcp/` (contracts.md section 9 lists its three commands): `http.rs` (Streamable
HTTP with rmcp, stateless, JSON answers; the token, Host and Origin checks), `endpoint.rs` (the file), `bridge.rs`
(`--mcp`), `tools.rs` (the tool registry: read-only and destructive annotations, the data folder gate, credential fields
blanked (`redact.rs`: nothing else is redacted since 0.2.0-dev.32.36; `diagnose` builds its report with
`kiln_manage::report::Redactor::off`, which `write_zip`/`zip_bytes` refuse), the
audit line, the confirm rule), `read.rs`, `change.rs`, `package.rs` (where a package was built) and `destructive.rs`
(the tools; each calls its Tauri command's code, the `_to` forms whose events reach the window through a `Sink`),
`confirm.rs` (the questions: `kiln://mcp-confirm` events with a key, values and lines the page says in the player's
language, `EN` for launcher.log; answered with `mcp_confirm_answer`), `audit.rs`. The popup is
`launcher/src/components/McpConfirmDialog.tsx` with its queue in `launcher/src/shell/mcpConfirm.ts` (and its desktop
notification, `mcpAskEvent` in `launcher/src/shell/trayNotify.ts`, target `ask`); its words are `mcpConfirm.*` in the
locales. Tests: `launcher/src-tauri/tests/mcp.rs` (a fixture data folder, removed when the tests
end; the token, Host and Origin checks, the switch, the file's permissions, every tool's answer with the real data and
the support report still redacted, links, paths and error text as they are and only credentials left out, every change
tool's effect and launcher.log line, every destructive tool refused without confirm, on No and on no answer and run on
Yes, packages from this PC and from elsewhere, `server_deploy`'s bundle choice and refusal while the server runs,
`profile_activate` while the game runs, the endpoint file after a data
folder move, the questions' English against en.json, `--mcp` as the real program, the token only to a running launcher,
at most 3 questions and a question gone with its call, paths and links refused, a sync that
removes asks, `server_create`'s port and folder), `launcher/unit/mcp-setting.test.ts` (the Settings group) and
`launcher/unit/mcp-confirm.test.tsx` (the popup and its notification).
