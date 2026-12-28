# Commands v2 (`Kiln.Commands`, Brigadier-style)

`managed/services/Kiln.Chat/{Commands,CommandTree,CommandArgs,CommandAttributes,Console}.cs`. The plain registry of
`docs/kiln/services/chat.md` keeps working unchanged; typed commands add parsing, help, completion and permissions.
Tests: `managed/tests/Kiln.Api.Tests/CommandsTests.cs`; lab: `mods/tests/api-test`.

In chat, a slash line naming no Kiln command passes through to the game and other mods untouched; Kiln's "Unknown
command" reply is the server setting `"unknownCommands": "reply"` in `kiln/config/chat.json`
([chat.md](services/chat.md#server-settings)).

## WorldEdit-style doubled slashes (since 0.2.0-dev.32.16)

Names and aliases may have **one leading `/`**, in both `Commands.Register` forms, `Commands.Literal(...).Alias(...)`
and `[Command]` methods. Register `"/set"` to run `//set`; give a normal command the alias `"/s"` to run it as `//s`.
Only the first prefix is stripped: the second slash belongs to the registered name. Help, completion, typed arguments,
permissions, ownership and unload use that same name/entry, not a second command-dispatch path. A leading-slash name
has a distinct permission node, for example `mymod.command./set`; an alias keeps its primary command's node and level.

**Unregistered `//...` lines remain ordinary chat, byte for byte, even with `unknownCommands: "reply"`.** A registered
normal name `set` does not claim `//set` unless the leading-slash name or alias was explicitly registered. `//`, `// x`
and unregistered `///x` stay chat too. Slash-only names, two leading slashes and embedded slashes are rejected.
The 48-character name limit includes the optional slash. `Commands.Prefix` still supplies the first prefix: with a
custom prefix `!`, name `/set` is typed `!/set`, not `!!set`.

| Capability | Kind | Says |
|---|---|---|
| `chat.double_prefix` | managed (Kiln.Chat), static, no game dependency | the parser accepts leading-slash command names and aliases; guard `Commands.DoubledPrefixAvailable` |

Doubled-prefix commands are **not run from console command files**: there every line starting with `//` stays a
comment, as before ([Console folder](#console-folder-and-kilnctl-cmd)). Chat and `Commands.Execute` run them.

Leading-slash registration throws `KilnUnavailableException` with the capability's reason if that row is held off.
No native chat/EMF parser change or game-build symbol is needed. Host tests cover exact unknown-chat pass-through,
plain/typed aliases, completion, permissions, unload and console-file comments; typing and completion in a real game remain
unverified.

## Declaring
Attribute methods (Kiln registers them on a `Mod` before `OnLoad`; elsewhere `Commands.RegisterAll(obj)`):
```csharp
[Command("heal", Description = "heals a player", Permission = CommandPermission.Admin, Aliases = ["hl"])]
private string Heal(CommandContext c, Player target, [Range(1, 1000)] int amount = 100) => $"healed {target.Name}";

[Command("zone create")]  private void Create(string name, WorldPosition at, double radius = 10) { ... }
[Command("zone delete", Permission = CommandPermission.Console)] private void Delete(string name) { ... }
[Command("say")]          private string Say([Greedy] string text) => text;
[Command("wait")]         private string Wait(TimeSpan time, [TimeOfDay] double until, Mode mode = Mode.Forward) => "...";
```
Parameters: an optional `CommandContext` first, then arguments in order; a default value makes it optional. Return
void, a string (the reply) or a Task (its failure is told to the source). Methods sharing the first word form one
command; a subcommand stricter than the command gets its own node (`<mod>.command.zone.delete`), `Node = "..."`
overrides it.

Builder:
```csharp
Commands.Register(Commands.Literal("give").Describe("gives items")
    .Then(Commands.Argument("player", Arg.Player())
        .Then(Commands.Argument("item", Arg.Item())
            .Executes(c => Give(c.Get<Player>("player"), c.Get<ItemInfo>("item"), 1))
            .Then(Commands.Argument("count", Arg.Int(1, 999)).Executes(c => ...))))
    .Then(Commands.Literal("all").Requires(CommandPermission.Admin).Executes(...)),
    CommandPermission.Everyone);
```

Native plugins declare commands through [`kiln.chat.commands`](services/chat.md#native-commands-kilnchatcommands).
Kiln.Chat shows the mod's name in help. As an admin, use `/help <name>` to see the exact permission node.
Kiln [normalizes both parts](services/chat.md#native-commands-in-kilnchat) of `<owner>.command.<name>`.
You can complete them by name and run them from chat, the console folder or `kilnctl cmd`. The reply may arrive
on a later step.

## Argument types (`Arg.*`)
| Factory | Text | Value |
|---|---|---|
| `Int(min,max)`, `Double(min,max)` | `5`, `-2.5` (invariant) | int, double; out of range is an error |
| `Bool()` | on/off, true/false, yes/no, 1/0 | bool |
| `Word()`, `String()`, `Greedy()` | one word / word or "quoted text" / the rest as typed | string |
| `Enum<T>()`, `Choice(...)` | a name, any case | T / string |
| `Suggest((prefix, source) => names)` (since 0.2.0-dev.32.17) | one word, as `Word()`; any word parses, the names are only offered | string |
| `Player()`, `Players()` | name (exact, else unique prefix), entity id, `@s`, `@p`, `@r`; `Players` also `@a` and filtered selectors | `Player` / `IReadOnlyList<Player>` (a `ChatPlayer` parameter works too) |
| `Entity()`, `Entities()` | entity id, `@s`, `@p`, `@r`, `@e[...]` (one match for `Entity`); `Entities` also comma lists of ids and player names | `EntityId` / `IReadOnlyList<EntityId>` (`EntityId[]` parameters work too) |
| `Position()` | `x y z`, `~` / `~5` relative to the source player | `WorldPosition` |
| `Item()` | name, display name or id (Kiln.Items catalog) | `ItemInfo` |
| `Duration(min,max)` | `90s`, `5m`, `1h30m`, `250ms`, `00:05:00`, seconds | `TimeSpan` |
| `TimeOfDay()` | `7`, `07:30`, `7pm`, `noon`, `dusk` | double hours |

### Target selectors (`@s @a @p @r @e`)
`Selectors.cs` (`EntitySelector`, `Selectors.Select/Entities/Players` for mods). Players come from Kiln.Players,
other entities from Kiln.Spawn's entity map (template name, display name, kind, position).

| Selector | Matches | Default sort / limit |
|---|---|---|
| `@s` | the player running the command | - |
| `@a` | every player in game | arbitrary |
| `@p` | the nearest player (to the source, or `x= y= z=`) | nearest, 1 |
| `@r` | a random player | random, 1 |
| `@e` | every entity, players included | arbitrary |

Filters in brackets, comma separated (spaces inside the brackets are fine: the tokenizer keeps `@e[...]` together):
`type=` a kind (`player creature npc prop pickup other`) or a template name (`Enemy_Vukah_Melee`, wildcards
`Enemy_Vukah*`, or the catalog display name `Vukah`), `name=` a player name (or a template's display name),
`distance=` metres from the origin (`10`, `..10`, `5..`, `5..20`), `x= y= z=` the origin (default: the source
player's position; the console has none, so `@p`, `sort=nearest` and `distance` need them there), `limit=`,
`sort=nearest|furthest|random|arbitrary`. `type` and `name` take `!` (`type=!player`) and may repeat.
Note: `type=creature` uses Kiln.Spawn's name-based kinds, so creature weakspots (`Enemy_Weakspot_*`, child entities)
count as creatures; use a template name to get only the creatures themselves.
Errors are specific: `@e[type=creature] matched 9 entities; add limit=1 (and sort=nearest) for one`, `@p needs a
position: run it as a player in game or give x=,y=,z=`, `no player is online`, `unknown filter 'colour'`.
```
/kill @e[type=Enemy_Vukah*,distance=..30]          /tp @p ~ ~10 ~          /heal @a[distance=..20]
/inspect @e[type=npc,sort=nearest,limit=1]          /give @r[limit=3] Wood 10
```
Lab (events-test, console source with `x= y= z=`): `@e[type=Enemy_Vukah*,distance=..5]` = the two Vukahs spawned
there, `sort=furthest,limit=2`, `type=Vukah` (display name) with `distance=1..9`, `@e[type=npc]` = the 6 villagers
and the base's NPC entities, spaces inside brackets, the error lines above.

Parsing tries subcommands first, then arguments in order, with backtracking; the deepest, most specific error is
reported with the usage: `65 is out of range (whole number 1..64) (<count>). Usage: /give <player> <item> [count] | ...`.
`CommandContext.Get<T>(name)`, `TryGet`, `GetOrDefault`, `Has`, `Values`; the plain `Args`/`Int(i)`/... still work.

## Help, completion, describe
- `/help` lists what the source may use (single-slash commands alphabetically before doubled-prefix `//` commands;
  `[Server] ` omitted for the local host player in a hosted/singleplayer session, kept for remote and dedicated-server
  players); `/help <cmd> [sub]` shows the description, every usage line the source may
  use (`/zone create <name> <at> [radius]`), the argument types and (for admins/console) the permission node.
- `Commands.Complete(source, "/heal Al")` → `CommandCompletion(Start, Suggestions)`: command names, subcommands, player
  names, enum values, `@s @p @r @a @e[`, `~`, item names (2+ characters), `on/off`, placeholders like `<amount>`.
- Live names (since 0.2.0-dev.32.17): `Arg.Suggest((prefix, source) => ...)` asks your mod at each completion, so lists
  that change while the game runs complete without registering the command again (materials that load late, a player's
  saved schematics, tools). `Choice` stays the fixed list that also refuses other words; `Suggest` never refuses a word.
  ```csharp
  Commands.Register(Commands.Literal("/set")
      .Then(Commands.Argument("material", Arg.Suggest((prefix, source) =>
              _materials.Where(m => m.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))))
          .Executes(c => Fill(c.Source, c.Get<string>("material")))));
  ```
  The callback runs on the server's tick, where completion runs (chat Tab completion, and the Commands page's Use, which
  fills the chat line), as your mod, and is not called after your mod unloads. `source.Player` says who is typing, so each
  player can get their own names. Kiln reads everything you return, with no time or name-count limit: a slow or infinite
  callback or enumerable holds up the server tick like any other mod code. An exception means no suggestions for that
  keystroke (the first one is logged). Your order is kept and not filtered by the prefix; only names that cannot round-trip
  as one word are left out (null or empty names, whitespace, quotes, backslashes, control characters or invalid Unicode).
  Existing consumers keep their own limits: `Commands.Complete` returns distinct names up to its `max`; chat's wire format
  carries at most 20 names of at most 128 UTF-8 bytes each. Chat requests are limited to 10 a second per peer to prevent
  remote players flooding the server; this is not a limit on calls to `Commands.Complete`.
- `Commands.Describe(source)` / `CommandInfo.ToJson(source)`: name, aliases, description, node, level, owner, usage
  lines and the argument tree (types, ranges, options) for a dashboard.

## Permissions
Every command has a node, default `<owner>.command.<name>`, registered with Kiln.Permissions at the command's level
(`Everyone`, `Admin`, `Console`). Console: always allowed. Remote tools: as before (Everyone, or declared admin).
Players: `Permissions.Has(source, node)` (permissions.json rules, groups, user groups; default by level). Console-level
nodes need a rule naming them exactly. A command registered from a mod's own thread, a timer or the rest of an `await` had the
node `kiln.command.<name>` before 1.0 and has `<mod>.command.<name>` now; a rule for the old node
[still decides](permissions.md#for-mods). `CommandSource.ForSteamId(id)` runs as a player known by SteamID64 only
(dashboard "run as", tests); `CommandSource.Has(node)`; a `CommandSource` converts to a `PermissionSubject`.

## Events
`CommandExecutingEvent` (cancelable, `CancelMessage`), `CommandExecutedEvent` (result, ms), `ChatMessageEvent`
(cancelable, rewritable). See `events.md`.

## Console folder and `kilnctl cmd`
`kiln/control/console/<name>.cmd` → `<name>.result.json` (checked about once a second, off the tick, since 0.2.0-dev.32.37). One command per
line, `//` comments. Every line starting with `//` is a comment, even when its first word names a registered
doubled-prefix command: `//set` commands are not run from command files (a comment like `//set the time` never runs);
directives `#as console | #as remote <name> [admin|user] | #as steam <id> [name] | #as player
<name>` switch the source of the following lines; `#complete <text>` returns completions. Result:
`{ file, ok, time, results: [{ line, source, ok, found, denied, canceled, parseError, error, output[] | completions[], running? }] }`.

Who the lines run as: on a dedicated server, the console. In a game that hosts its own world (single player or a
co-op host, where the folder is the only way in when chat is off), once its local player is in the world, the console
*acting as that player*: `source` reads `console as <name> (entity <id>)`, `CommandSource.IsHostConsole` is true,
`Player` is the host's character, so commands that need a player (a position, `@s`, `~`) act on it, and the rights
stay the console's. `#as console` switches back to the plain console.

**A paused game.** The folder is read on Kiln's service tick, which runs with the world's steps. A single-player world
stands still while a menu that pauses it is open (the game's pause menu, for one), so no step runs
and the folder's commands wait: they run, and the result file is written, within a quarter of a second of the game
going on. They are not run outside a step on purpose: a command acts on the world, which only its tick thread may
touch, and the paused game runs none (0.2.0-dev.31.33: checked for Living Legends; nothing changed).

An async command (a handler returning a Task) gets its outcome in the result when it ends: the file is written then,
with every line it replied and its error, or after 10 s with `"running": true`.

The log line `command /<name> by <source>: <outcome>` says what the command ended with: `ok`, or its error. A refusal
counts as an error only when the handler says so: `c.Fail("...")` or `throw new CommandException("...")`. A reply is a
success, so a command that can't do its job should fail rather than reply.

```sh
target/release/kilnctl cmd <instance|server dir> help apitest      # cargo build --release -p kilnctl
kilnctl cmd ~/srv/enshrouded/labs/api --as steam:76561190000000002:Gus apitest vip     # exit 1: denied
kilnctl cmd ~/srv/enshrouded/labs/api --complete "/apitest m"
kilnctl cmd <instance> --json time set 7                                                # raw result
```
`kilnctl cmd` exits with 0 when the commands finish successfully and 1 if a line fails. Exit 2 means the
console folder reported a command still running or the file did not arrive within `--timeout` (default 15 s).
The console folder waits up to 10 seconds for async completion. A command can still run when a paused world
resumes. Check the server log before retrying. With `--json`, check each line's `running` flag for pending work.

## Kiln's own commands
These come with Kiln, without any mod of your own. Type them in the chat, or use the
[console folder or `kilnctl cmd`](#console-folder-and-kilnctl-cmd) without the `/`. `/help` lists the ones you may
run, and `/help <name>` explains one. Admins and the console also see its permission node. Only commands from
active services appear. The tables give the default permissions. "Admin" means Kiln's admin check ([Permissions](#permissions)).

### For everyone
| Command | What it does |
|---|---|
| `/help [command]`, `/?` | lists the commands you can use, or explains one |
| `/quests`, `/quest <id>`, `/quest start <id>`, `/quest abandon <id>` | your mod quests: the list, one quest's steps, start it, give it up ([Quests](services/quests.md)) |
| `/talk [number\|end]` | talks to the quest character next to you and answers a conversation |
| `/talents [tree] [unlock <node>\|lock <node>\|respec]` | your points and nodes in the talent trees of mods ([Skills](services/skills.md)). `/talents <tree> grant <points> [player]` is for admins |
| `/cast <ability>` | casts an ability a mod added ([Abilities](services/abilities.md)) |

### For admins
| Command | What it does |
|---|---|
| `/kick <player> [reason...]` | kicks a player who is in the game (they can join again) |
| `/ban <player\|steamid> [<n>m\|<n>h\|<n>d] [reason...]` | bans a player by Steam id in Kiln's ban list, kept for every world of this server, and kicks them if they are in the game |
| `/unban <steamid\|accountid>`, `/bans` | removes a ban; lists the bans |
| `/creative ...` | creative mode for one player ([below](#creative-onoff-player-creative-status-kilnrules)) |
| `/unlimitedflight on\|off\|status` | unlimited gliding for yourself ([below](#unlimitedflight-onoffstatus-kilnrules)) |
| `/noclip [on\|off [player]]`, `/noclip status` | flying through terrain and walls. Only where the server's `rules.json` sets `allowNoClip` ([Rules](services/rules.md)) |
| `/rides list`, `/rides end <id>` | lists or ends riding sessions. Copy the full `world/body/generation/sequence` from the list |
| `/instances [player\|entity]`, `/instances claim\|discard ...`, `/instances entities [mod] [page]` | the data mods keep on single items and creatures: show it, hand a record to a holder, throw it away ([Saves](services/saves.md)) |
| `/playerstorage list <player>`, `/playerstorage release <player> <key>` | what this server keeps in a character's extra storage; `release` tries to return a held or parked item to the backpack |
| `/kiln.buffs [player\|entityId]` | the room for effects (buffs) on a character and who holds it |
| `/kiln.templates` | the room left for creature templates and action sequences, and what each mod uses ([Room for creatures](services/gamedata.md#room-for-creatures)) |
| `/questadmin list\|status\|reload\|state\|start\|complete\|fail\|reset\|step\|advance\|signal ...` | the mod quests of the world or of a player ([Quests](services/quests.md)) |
| `/chars list\|reset\|delete ...`, `/profile list\|capture ...`, `/world-quests reset` | server characters and saved profiles (servers only) |
| `/creature ...` | creatures: `status`, `near`, `inspect`, `set`, `ai`, `reset`, `spawn`, `dummy`, `despawn`, `variants`, `catalog`, `cmd`, `watch`, `ready`, `rules`, `attack`, `aiswitch`, `target`, `animals` ([Creatures](services/creatures.md)) |
| `/build ...` | world edits: `pos1`, `pos2`, `sel`, `capture`, `paste`, `list`, `undo`, `redo`, `history`, `dig`, `add`, `flatten`, `smooth`, `paint`, `prop`, `bases`, `release`, `status` ([Build](services/build.md#commands-build-admin-only)) |
| `/structure list\|place\|event\|forget ...` | the structures that mods bring as data files |
| `/repl stats\|watch\|capture\|component ...` | the network inspector: what the server sends each player (read only) |

### Developer tools
| Command | What it does | Who |
|---|---|---|
| `/devtools bindings\|hooks`, `/devtools status\|log\|resources`, `/devtools systems\|types`, `/devtools open <window>` | the last two forms toggle client windows. The others print text | everyone; `status`, `log` and `resources` admin |
| `/types <words>`, `/type <name>` | the game's types and their fields | everyone |
| `/systems [find <words>\|off\|top [count]]`, `/systems profile on\|off`, `/systems allon` | the game's systems and how long each takes | everyone; `profile` and `allon` admin |
| `/system <name> on\|off` | switches one of the game's systems off or on until switched back or a restart | admin |
| `/component <entity> <component> [path] [value]` | reads a value of an entity; with a value, writes it | everyone; writing is for admins |

### Kiln.Admin's commands
Kiln.Admin is the server's admin tool. The server pack installs it. These are all for admins, except `/team`.

| Command | What it does |
|---|---|
| `/level <player> [level]` | shows or sets a player's level |
| `/xp <player> <amount>` | gives experience |
| `/skillpoints <player> [amount]` | shows or gives skill points |
| `/skill <player> list\|unlock <node> [force]\|lock <node> [force]\|respec` | the game's skill tree of a player |
| `/knowledge <world\|player> get\|grant\|revoke <id or name> [value]`, `/knowledge <world\|player> count` | what the world or a player knows (unlocks, recipes) |
| `/journal <world\|player> [quest]` | the state of the game's own journal quests |
| `/rays [seconds]` | which mods used the shared ray checks ([below](#rays-seconds-kilnadmin)) (since 1.0) |
| `/team create\|invite\|join\|decline\|leave\|remove\|lead\|list` | player teams, where the server allows them; also typed as `!team` |

A mod's own commands are listed by `/help` too. EMF mods' commands are explained in [EMF](emf.md#commands).

### `/rays [seconds]` (Kiln.Admin)
Since 1.0, Admin level: which mods used the ray checks that all mods share, added up over the next seconds (default 5, up to
60; at most 8 from the console folder and `kilnctl cmd`) and answered once. What it shows:
[queries.md](services/queries.md), "Who used it".

### `/unlimitedflight on|off|status` (Kiln.Rules)
**Unlimited Flight** is Kiln's optional glider-only feature, independent of Creative. It starts **off** and needs no
separate mod. Host/admin only by default, node `kiln.command.unlimitedflight` (level Admin); the existing command
permission rules apply. It always acts on **your own character**: there is no player argument or bare toggle.
- `/unlimitedflight on` requests gliding without stamina drain and S/W glider steering: **S** pitches up, letting go
  holds the pitch, **W** dives. You still need an equipped, open glider. Gravity, glide speed and sprint boost are
  unchanged; a climb can cost speed. Hits, landing, water and closing the glider still end a glide normally.
- `/unlimitedflight status` reports whether this command is off, on, partially working or inactive, and the **current
  combined** glide rules. It names denials in the server's `rules.json`, missing hooks, or steering waiting for your
  game's hook confirmation. A joining game is asked to try again; a game without Kiln's rules channel is refused.
- `/unlimitedflight off` removes **only this command's own rule set**. Creative and other mods' rules remain, so
  another rule set may still give you unlimited gliding or steering. Repeating on/off is safe. Leaving or closing the
  world clears the command's state; it is not saved.
- The host's game and a Kiln client with the rules channel use the existing supported rules path. Offline, use the
  [hosting game's console folder](#console-folder-and-kilnctl-cmd): `unlimitedflight on`, `unlimitedflight off` or
  `unlimitedflight status` acts as the host. A dedicated console has no character; a joined game's local console must
  use server chat instead.
- This is **not** free-character flight and grants no building permissions, free crafting, invulnerability, general
  stamina refill or other Creative rules. It never changes the server's limits, and it is not the ShroudForge-format
  mod SF Unlimited Flight. See [Rules](services/rules.md#unlimited-flight).

### `/creative [on|off] [player]`, `/creative status` (Kiln.Rules)
Creative mode for one player: the `creative` rules preset (Kiln.Rules: Kiln's own, or the server's
`<configDir>/rules/creative.json`) applied for the session. Node `kiln.command.creative`, level Admin. The command is
Kiln.Rules' (loaded on servers and in every game), so it is there wherever a world runs: a dedicated server, a game
hosting a co-op world, or a world played offline. `Creative.Set(player, on)` does the same from code.
- `/creative` toggles it for yourself; `/creative on|off` sets it; a player name does it for that player;
  `/creative status` lists who has it, then in plain words what works in this game and what does not ("Working here:
  flying while building, building outside bases, ..., free crafting, craft buttons, kept ammunition and thrown items,
  kept food and potions, map reveal. Not available here: ..."). The craft buttons and the map reveal are the game client's
  hooks: a dedicated server never lists them as missing. Since 0.2.0-dev.32.12 a last sentence says each player's map
  reveal as their game reported it ("Map reveal (reported by each player's game): Alice 400 m and
  Bob whole map (kept, not in use)."; "Map reveal: none reported (older clients do not report)." otherwise; a game with an older Kiln reports
  nothing).
- `/creative effect` lists all effect names and their Creative/requested, effective, restore and lock status;
  `/creative effect <name>` inspects one. `/creative effect <name> on|off [player]` changes only that effect while
  Creative is active; `/creative status <player>` lists that player's effects. The same Admin node still applies.
  Names and grouping are in [Modular Creative effects](services/rules.md#modular-creative-effects).
  `on` restores the captured entry preset values, **not** hard-coded full-strength defaults; `off` withdraws Creative's
  grant, not other owners' grants. Unknown, excluded or denied `on` requests do not mutate the set. Since
  0.2.0-dev.32.37 the player's choice is kept (`<configDir>/rules/creative-choices.json`, by character or Steam id) and
  applied again whenever creative mode is turned on for them ([Kept choices](services/rules.md#creative-menu)).
- Who may: admins (the server user group's kick/ban right, or a permissions.json rule). In a world a game hosts, the
  host's group has every right, so the host may. In a world played offline the game's chat works since
  0.2.0-dev.32.11 ([Offline worlds](chat-history.md#offline-worlds)); a console file (`kiln/control/console/<name>.cmd`
  in the game folder) works too, its lines run as the host's character with the console's rights (see "Console folder"
  above).
- What it gives (Kiln's preset): the game's building fly mode anywhere (the character lands where the flight ends),
  building outside bases and in no-build zones, near enemies and in the Shroud, free building (dismantling gives
  nothing back), tools that break blocks and terrain in one hit, no damage, health, stamina and mana kept full, water
  containers kept full, the Shroud timer frozen (the Shroud cannot kill; it counts down again from the same number
  after `/creative off`), and a steered glider: unlimited and without gravity, S raises the glider's nose (up to 85
  degrees), letting go holds the pitch, W dives as in the game, and Shift speeds it up along the nose (up to 35 m/s,
  climbing at up to 15 m/s); in a game whose Kiln has no steering hook (an older Kiln on a dedicated server) the glide
  is the earlier one, like a plane (S climbs, W dives along a path, letting go settles into a normal glide); free crafting (the game's crafting menu crafts
  without the ingredients, nothing is taken) and arrows, thrown items and staff ammunition that are not used up (on a
  build where Kiln has those hooks; `/creative status` says). Not other players' bases: the server's `rules.json`
  must allow that. Turning it on grants no levels, XP or unlocks (taking *Skill Point* in the creative menu or
  `/creative give` grants unspent skill points up to what the game's skill-point rewards can still give; not yet seen
  in a real game); it is meant for throwaway or creative worlds.
- Refused for a player whose game has no Kiln with the rules channel (flight and building need it). The host of a
  world always qualifies.
- It ends with `/creative off`, when the player leaves, or when the world closes. A flight outside a base ends at once
  and sets the player down on the ground. Builds placed outside bases stay in the save.
- Remote tools: Kiln.Admin's existing mutation op `creative {entity, effect, on}` changes an effect (explicit boolean required);
  `creative {entity, on?}` still controls the whole mode, and read-only `rules {entity}` includes effect status. These call the same (docs/kiln/launcher/admin-protocol.md).
- `/creative give <player> <item> [count] [level]`: items from the catalogue for a player in creative mode (refused
  otherwise), up to one stack and at most 9,999 items; gear at a supported level. What is refused without asking the game
  (a count over the stack, a level on what is not gear, an item this world doesn't have, a build that cannot give) fails
  the command with the reason (since 0.2.0-dev.33.34; before, it said it was giving and gave nothing). Otherwise it says
  it is giving, the player is told the outcome (`Received 7 x Wood Logs.`), and kiln.log has
  `kiln.rules: creative: <name> took ...`, or `... gave nothing: <why>` for a refusal that came after that reply.
- `/creative time <time>`: jumps the world's clock forward to a time of day (`7`, `07:30`, `7pm`, `dusk`).
- `/creative flight off|unlimited|buildingarea [player]`: character flight for a player in creative mode (jump to take off,
  or Kiln's flight key with the Flight key take-off picked in Settings > Kiln > Character flight; hold jump or up to
  climb, sneak or down to sink, sprint for speed). The pick is kept like the effects. Allowed on every server since
  0.2.0-dev.33.27 unless its `rules.json` sets `"allowCharacterFlight": false`; then refused with the reason
  (docs/kiln/services/rules.md "Character flight").
- While Creative Mode (Nexus 146) runs in the same game through kiln-flame (since 0.2.0-dev.32.37; before, everything
  here was refused): every command works, and the player picks which mod does what with `/creative effect <name> off`
  (kept). Kiln's `character-flight` and `no-clip` start off unless the player turned them on themselves, so Creative
  Mode's own flight flies them. The chat line and kiln.log say which mod flies them. `/creative status` starts with a
  note that both run ([services/rules.md](services/rules.md#creative-menu)).
- `/creative cycle normal|stopped|fast`: the day and night cycle for the whole world until it is set back or the server
  restarts: stopped (the sun stands still, sleeping doesn't move it), fast (a whole day and night in about 90 s).
- The same in the game's **creative menu** (F7, or Creative in the pause menu; docs/kiln/services/rules.md "Creative
  menu"), and for remote tools Kiln.Admin's ops `creative_give {entity, item, count?, level?, rarity?}` and
  `creative_cycle {mode}`.
