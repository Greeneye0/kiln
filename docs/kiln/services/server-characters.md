# Server characters and character profiles

A dedicated server can give each character a separate life on one world. The player keeps their own character for
single-player and other servers. Progress here stays here across saves, leaving, rejoining and restarting the server.
The feature is off by default.

**Choose the starting profile before you turn it on.** The first join after that makes the server's copy of a character,
and the profile decides what goes into it. The built-in `fresh` starts every character at level 1 with empty bags and no
quests or skills on this server, also those of players who have played here for months. For a server that already has
players, use the first of the two setups below.

## Your server already has players: keep what they have

1. Stop the dedicated server and make a backup of its world.
2. Save this profile as `kiln/config/character-profiles/keep-everything.json`:

```json
{
  "name": "keep-everything",
  "displayName": "Keep everything",
  "revision": 1,
  "parts": {
    "quests": "keep",
    "knowledge": "keep",
    "level": "keep",
    "skills": "keep",
    "inventory": "keep",
    "equipment": "keep",
    "buffs": "keep",
    "appearance": "keep",
    "spawn": "keep",
    "modData": "keep"
  }
}
```

3. Put this in `kiln/config/server-characters.json`:

```json
{
  "enabled": true,
  "profile": { "default": "keep-everything" },
  "key": "character",
  "mode": "persist"
}
```

4. Start the server and check `kiln.log` for `server-characters: enabled`. At a player's first join the log says
   `server-characters: created`, with `keep-everything`, the character's level and `Applied` behind each part.

Write out all ten parts. For omitted parts, `fresh` keeps appearance and resets everything else.
At the first join the server takes the character
as the player brings it: level and XP, skills, bags, worn gear, food, recipes and other knowledge, the game's quest journal
and the look. The spawn point stays the one this world has for that player. From then on the server plays its own copy, and
progress made here no longer goes into the player's own file. Leave `mode` on `persist`: with `everyJoin` the server would
take the player's own file again at each join and drop what was earned here.

**What `keep` cannot bring over**

- **What Kiln mods stored for this character on this server before:** progress of quests a mod adds, currencies and other
  values that belong to the world, items in extra storage a mod adds, and data a mod keeps on a single item. Server
  characters keep their own set of these, and it starts empty. The old set stays in the world's files and counts again when
  you turn the feature off. If your mods store such things, try it with one character on a copy of the server first.
- **Mod data that travels with the character** (counters, mod skills) comes from the player's own Kiln, once, at that first
  join. A player without Kiln brings none, and the server's earlier copy is not used. With `"importProgress": false` in
  `characters.json` the server refuses the join instead.
- **The explored map and heard voice lines** are only on the player's PC. The player still sees them.

A character that has never been saved is refused, and so is one whose skills cost more points than this server grants or
include a skill it doesn't have. The log gives the reason. `keep` believes the character it is given, edits included.

**Already started with `fresh` by mistake?** The players' own characters are unchanged. Deleting a server copy loses
the progress that character made here. Stop the server and back up the world before doing this.

1. Set up `keep-everything` as above and start the server. Check `kiln.log` for `server-characters: enabled, profile keep-everything`.
2. With the affected player offline, find the character in `chars list`. Check the name and copy the full key.
3. Run `chars delete <key>` only for the copy you want to replace. At the next join the server takes the player's own
   character. `fresh` also reset the respawn point. The player can choose a new one in the game.

## Start everyone fresh

This is for a new server or a new season: everyone begins at level 1 here, whatever they bring.

1. Stop the dedicated server. Put the following in `kiln/config/server-characters.json`.
2. Start the server and check `kiln.log` for `server-characters: enabled`.
3. Join with a character that has been saved locally at least once. For a brand-new character, enter a local world
   and leave normally first. A creator-only upload has no complete save to return, so the server refuses it.

```json
{
  "enabled": true,
  "profile": { "default": "fresh" },
  "key": "character",
  "mode": "persist"
}
```

The built-in **fresh** profile keeps appearance. It starts the character at level 1 with zero XP, an empty player
journal, no other player knowledge, skills, inventory, equipment, food buffs or carried mod data, and the world's
starting point. The game can still grant its normal introductory objectives and world unlocks after spawning.
Shared quest progress belongs to the world. Changing a profile never resets it.

## How saves work

At login the server retains the exact original upload in memory for this connection. At creation it takes only
the parts marked `keep` from that character. It builds the server save before the game loads the player. On later
visits in `persist` mode the server loads its saved copy. Editing a local save cannot change that existing progress.
A server that explicitly keeps items, skills or other local values at creation accepts those values, including edits.

On each world save and on leave, Kiln saves the new state on the server and returns the **original** upload to the
client. The client can finish its normal exit and save its own character. Kiln never sends the server character to
the player's file or writes server progress into the client's Kiln sidecar. With the feature off the normal game
and [character data](character-data.md) paths apply. The server keeps any existing server saves for later.

**Older local saves can change format.** The game can upgrade a character and remove obsolete knowledge
before it sends the first upload. Kiln can only return the version it received. Back up older saves and load
and save them once locally with the current game first. The game also updates local metadata such as the
last played time. The vanilla client can display a previously tracked quest title even after its progress
is cleared. Check the active and completed quest lists for the character's actual progress.

The client alone owns the map fog and voiceover blocks. Vanilla clients continue to use their local exploration
and voiceover history. These blocks can change through normal play. A future Kiln client could keep a separate fog
file per server. The server cannot isolate those blocks in an upload.

## Options

The [settings schema](../../../schema/server-characters.schema.json) describes the JSON. Apply changes with a server restart.
Use strict JSON and the exact spelling below. When enabled, invalid settings, a missing profile or an unsupported
server build cause a refusal with a reason in the server log. Check for the enabled message before admitting players.
If startup fails, stop the server and correct the reported problem. Setting `enabled` to `false` lets the server start
even if a previously selected profile has been removed.

```json
{
  "enabled": true,
  "profile": {
    "default": "fresh",
    "roles": { "Builders": "builder" },
    "players": { "123456789": "builder" }
  },
  "key": "character",
  "mode": "persist"
}
```

| Option | What it does |
|---|---|
| `enabled` | Defaults to `false`. Requires a dedicated server build with all the character hooks verified and enabled. |
| `profile.default` | Starting profile, normally `fresh`. |
| `profile.players` | Optional map from decimal account or Steam IDs to names. Account wins, then Steam ID when available at login. |
| `profile.roles` | Optional overrides by server user group, then Kiln permission groups. The first match applies after player overrides. |
| `key` | `character` by default. One save per world and CharacterId, bound to the account. `account` shares one save across that account's characters on this world. Switching key types selects a separate set of saves. |
| `mode` | `persist` by default. Create once, then play that save. `everyJoin` creates again at each login, useful for arenas. |

The game can upload a character before Kiln knows its Steam ID. Use the game account ID for a reliable player
override. If the configuration uses roles, no player override matches and the login record is unavailable, Kiln
refuses the join. It never borrows another connection's role from a reused player slot.

## Profile files

Save this example as `kiln/config/character-profiles/builder.json`. The [profile schema](../../../schema/character-profile.schema.json)
lists the fields. Names use 1 to 64 lowercase ASCII letters, digits, hyphens or underscores. Use a valid file name.
`fresh` is built in and cannot be overwritten. Increase `revision` when changing a profile. In `persist` mode,
characters remember their original rules and revision. A changed file applies to new creations. In `everyJoin`
mode, even a character with a pending partial reset starts from the currently selected profile. An explicit
`Recreate` supplies the profile for that join.

```json
{
  "name": "builder",
  "displayName": "Builder",
  "revision": 1,
  "parts": {
    "quests": "reset",
    "knowledge": "reset",
    "level": { "set": { "level": 1, "xp": 0 } },
    "skills": { "set": { "nodes": [], "unspent": 0 } },
    "inventory": {
      "set": {
        "main": [{ "name": "Consumable_Potion_Mana_T5", "count": 2, "slot": 0 }],
        "mainPages": 5,
        "extra": [],
        "backpackPages": 0,
        "actionbar": [2, 3, 0]
      }
    },
    "equipment": { "set": { "slots": {} } },
    "buffs": "reset",
    "appearance": "keep",
    "spawn": { "set": { "kind": "start" } },
    "modData": { "set": { "building-tools": "keep", "season-ranks": "reset" } }
  }
}
```

Each part accepts `"keep"`, `"reset"` or `{"set": ...}`. Keep reads the joining character at creation. Reset uses
a new character's state. Set takes the value from the profile. Omitted parts inherit the corresponding **fresh** rule.
Use names from the server's catalog. Raw game IDs, missing names and ambiguous entries are refused.

| Part | Value inside `set` |
|---|---|
| `quests` | `values` maps journal knowledge names to values. Includes the entry and every player object mentioned by step requirements, following named queries. Optional `records` maps Kiln player quest names such as `my-mod:my-quest` to their saved records. World quests are separate. |
| `knowledge` | `values` maps other player knowledge names to values, including recipes, lore and NPC knowledge. Use `"full": true` for the entire map including the journal. Avoid conflicting quest rules. Resetting only `knowledge` preserves the journal. |
| `level` | `level` and `xp` within that level. The server checks its progression table. |
| `skills` | `nodes` with English `name` and `level`. A name can end in `@x,y` to distinguish nodes. Optional `unspent` must agree with points earned from level and knowledge minus points spent. |
| `inventory` | `main`, `extra`, page counts and `actionbar` as in the example. Optional `references` maps `rangedWeapon`, `arrow`, `spell` and `fishingBait` to zero-based item indices in main then extra. |
| `equipment` | `slots` maps named equipment slots such as `ArmourHead`, `Glider` and `Backpack` to items. The named item must fit its slot. |
| `buffs` | Capture preserves opaque food and effect records in base64 `data`, the decimal `hunger` timer and five normalized `attributes`. |
| `appearance` | The 38 creator bytes as base64 `data` (capture a character to reuse a particular look), or the look by name (since 0.2.0-dev.33.17): `body` (`female`, `male`), `preset`, `voice`, `hair`, `beard` (`none` for none), `hairColor`, `beardColor`, `skin`, `eyeBrows`, `eyes`, as `CharacterCatalog` names them ("Preset 07", "Skin 03"; a mod's colour, preset or hairstyle by block name, `"my-mod:tiefling"`; a hairstyle or beard whose name another one has too, four "Hair: Pony Bun"s, by its item id in hex without `0x`, `"910b2b2d"`). Since 0.2.0-dev.33.18 also `parts`, mapping a `BodyPartSlot` name other than `hair` and `beard` (which `hair` and `beard` name), such as `head`, `eyeBrow`, `chest`, `hands` or `feet`, to a mod block key, a `CharacterCatalog` part name, or `"none"` to hide that slot; and `shape`, the body shape: `{"height": 1.2, "width": 1.1}`, also `labels`, `colliders`, `step`, `camera`, each finite and above 0. The preset applies first, as the creator applies it, then each named field and body part, over `data` when given, else over the joining character's own look. The 38 bytes stay vanilla-valid; a mod's look, body parts and the shape go into Kiln's look layer, written after the profile's mod data (the named looks, then the shape). Only what the profile names changes there (a preset names every field and the body parts); raw `data` without names clears the layer's looks and body parts but keeps the shape, before the mod data (a captured profile's `modData` holds the layer, so it keeps the captured mod looks), and `reset` clears the whole layer. See [appearance.md](appearance.md#server-characters); the launcher's profile editor sets the game's looks by tiles. |
| `spawn` | `kind` is `start`, or `base` or `savePoint` with `x`, `y`, `z` matching one loaded point on this world. Keep uses the world's choice for that player. |
| `modData` | Map mod names to `keep`, `reset` or a captured object of stored keys and values. Unlisted mods reset. |

Items use the exact catalog `name`. Optional fields include `count`, bag `slot`, gear `level` and four bytes of
`appearance` in hex. Give both the current and maximum amounts for durability or liquid. A socket has a
`name` and `level`. An empty name with level 0 means an open socket.

Each item type defines an ordered list of perks. Set the number available and unlocked with `maxUpgrades`
and `upgrades` (0 through 5). Optional `perks` lists the first unlocked perks by name in their original order.
If only the names are supplied, both counts default to the length of that list. If both counts are supplied,
`upgrades` must equal the number of names and cannot exceed `maxUpgrades`. The server refuses arbitrary
replacement perks or a different order.

Successful creations report `Applied` per part. Kiln logs `Unsupported` or `Failed` with a reason if it cannot
build the character. A rejected candidate leaves the previous save and pending request in place.

Kiln stores [carried mod data](character-data.md) separately for server characters. When a `keep` rule applies
to mod data, a Kiln client can offer that data once through `kiln:character` and carried counters and XP once
through `kiln:mod-values`. Both channels enforce the same per-mod choices. The list of names marked `keep`
must fit in 15 KiB of JSON. The server also enforces `importProgress` in `characters.json` and each value's
own import policy. A vanilla client has no Kiln sidecar to offer. The rule enables the offer, so an `Applied`
result for `modData` cannot confirm that the client had any data or completed the transfer.

In `persist` mode the server refuses local imports on normal return visits. Explicitly resetting `modData` reapplies
its profile rule on the next join, including any `keep` choices. A reset clears both the server ledger for
carried values and its copy for transport. World-only values, including currency, remain. Server storage
always ignores client copies. Resetting inventory clears server storage for that character too.

## Admin commands

Use the console or prefix these with `/` in chat as an admin. A player can be named by their full name, quoted if
necessary, or by the key from `chars list`. Use the key when two players have the same name. Keys and character
IDs take precedence over names. For a reset, each selected `keep` rule reads the character used on the next join.

| Command | Effect |
|---|---|
| `chars list` | List latest saves, levels, profiles and pending changes. |
| `chars reset <player> quests inventory` | Reapply only these profile rules on next join. Use `all` for all parts. Other progress remains. |
| `chars delete <player>` | Delete an offline character and its rolling copies. The next join creates a new character. |
| `profile list` | Show available profiles. |
| `profile capture <player> <name>` | Save all parts of the latest server snapshot as set rules. A capture fails if a value cannot be represented. |
| `world-quests reset` | **Affects everyone.** Explicitly clear shared world quest progress independently of any player profile. |

## For mods

The API lives in `Kiln.Saves`, namespace `Kiln`. This handler selects a profile when the specified player first joins.

```csharp
[Subscribe]
void ChooseProfile(ServerCharacterCreatingEvent e)
{
    if (e.Key.Account != 123456789UL)
        return;

    var profile = CharacterProfiles.Load("builder");
    if (profile is not null)
        e.Profile = profile;
}
```

Kiln can raise `ServerCharacterCreatingEvent` before the save arrives because the game needs the spawn point
to finish login. Use `e.Key` at this stage. If the player cancels the login, there may be no matching
`ServerCharacterCreatedEvent`. Wait for that event before recording a successful creation.

Read `ServerCharacters.Enabled` and `ServerCharacters.Status` for the active setting and refusal reason. On the tick
thread use `Get`, `List`, `Reset`, `Recreate`, `Delete` and `ResetWorldQuests`. A successful reset or recreation reports
`Pending` until the next join, so a late world save cannot undo it. `ServerCharacterCreatedEvent` reports the applied
rules. `ServerCharacterSavedEvent` reports successful writes and whether the request was final. Use
`CharacterProfiles.Capture` followed by `Save` to store a named profile. `List` and `Load` read the available profiles.

## On disk

Kiln writes `kiln/data/worlds/<world>/server-characters/<character-id>.ksc` or `account-<account-hex>.ksc`. The first
UTF-8 line is a JSON header with the character ID, account, name, profile and revision, timestamps, play time, level,
profile definition, pending changes, respawn scene and checksum. The rest is the game's uncompressed character upload
containing the entity and player knowledge. Atomic replacement keeps three rolling copies, `.1` through `.3`. Kiln
world backups include those files and the world's mod data. To recover an unreadable character, stop the server and
restore a known good backup. Kiln refuses to overwrite a character with a checksum or account mismatch.

A staged restore replaces the files in the backup. It leaves other files in place, including characters created
after that backup. Review `chars list` before reopening the server if you need an exact rollback. The three
rolling copies contain the game upload and header only. Restore a matching world backup to recover the
corresponding Kiln quest records, carried data and server storage as well.

See [character saves](../../re/characters.md), [quests](quests.md) and [knowledge](knowledge.md).
