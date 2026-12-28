# Permissions (`Kiln.Permissions`, like Forge's PermissionAPI)

`managed/services/Kiln.Permissions/`. Tests: `managed/tests/Kiln.Api.Tests/PermissionsTests.cs`; lab:
`mods/tests/api-test`.

## Native mods

There is no slot on `kiln.players` for `Permissions.Has`. The `KILN_PLAYER_CAN_*` bits are the game's user-group
rights, not this node check. The allow/deny lives in the managed store (registered node defaults, in-memory grants,
subject groups). A native reader of `permissions.json` would not see those and could disagree with `Permissions.Has`.
A native mod asks its managed half, or reads the bits on `KilnPlayer` only when it means the game's rights.

## For mods
```csharp
Permissions.Register("mymod.fly", PermissionLevel.Everyone, "fly around");   // default when no rule says otherwise
if (Permissions.Has(player, "mymod.fly")) ...                                // Player, EntityId, PermissionSubject
if (Permissions.Has(commandContext.Source, "mymod.fly")) ...                 // a CommandSource converts
var why = Permissions.Explain(PermissionSubject.ForSteamId(id), "mymod.fly"); // allowed, rule, from, groups
```
Levels: `Everyone` (allowed), `Admin` (allowed for admins), `Console` (players need a rule naming the node exactly).
Unregistered nodes count as `Admin`. Nodes are lower case, dot-separated `[a-z0-9_-:]` segments. Since
0.2.0-dev.32.16, a segment may have one leading `/` for a command name: `mymod.command./set` and
`mymod.command.set` are distinct nodes. Embedded/repeated slashes are invalid, and group names still forbid slash.
Nodes belong to the mod that registered them. Commands register `<mod>.command.<name>` (see `commands.md`);
aliases, including `//` aliases, use the primary command's node and default level.

A command that a mod registers from its own thread, a timer or the rest of an `await` had the node `kiln.command.<name>`
before 1.0 and has the mod's own node now. A rule for the old node in `permissions.json` still decides, unless a rule names
the new node exactly. A rule that names the old node also beats a pattern such as `mymod.*`, and any rule for the old node
beats `*`. `Permissions.Explain` shows which rule decided. Use the new node in new rules.

Subjects: `PermissionSubject.Console`, `.Remote(name, admin)`, `.ForPlayer(Player)`, `.ForPlayer(EntityId)` (looked up
through Kiln.Players), `.ForSteamId(id, name, rights, userGroupId)` (offline players, the dashboard), and since dev.27
`.ForPerson(PlayerRef)` with `Permissions.PersonHas(PlayerRef, node)`: asked by Steam id, so a ref kept from an
earlier session never answers for whoever has that entity slot now. They have names of their own, not overloads of
`ForPlayer` and `Has`, so code written for dev.26 compiles as it did.

## kiln/config/permissions.json
(With a profile loaded, the file is in the profile's config folder: [files.md](files.md).)

Written with defaults (and comments) the first time Kiln.Permissions is used; re-read within ~1 s when it or
`enshrouded_server.json` changes (looked at once a second on a pool timer, off the tick thread); a broken file keeps
the previous rules. If Kiln has to write the file while it is broken (a change from a command or a mod), your text is
first copied to `permissions.json.broken` (since 0.2.0-dev.33.38). If that name is taken, Kiln adds `.2`, `.3` and
so on. If the copy fails, Kiln leaves the original file alone.
```jsonc
{
  "kickBanIsAdmin": true,          // a user group that may kick/ban counts as admin for "admin" nodes
  "defaultGroup": "default",       // every player is in it
  "groups": {
    "default": { "admin": false, "inherits": [], "nodes": [] },
    "admin":   { "admin": true,  "inherits": [], "nodes": ["*"] },
    "builders":{ "admin": false, "inherits": ["default"], "nodes": ["mymod.build.*", "-mymod.build.nuke"] }
  },
  "userGroups": { "Admin": ["admin"], "Friend": ["builders"] },   // enshrouded_server.json userGroups name -> groups
  "userGroupIds": { "3": "Friend" },                              // optional: game group id -> name
  "players": { "76561198000000000": { "name": "note", "groups": ["builders"], "nodes": ["-mymod.fly"] } }
}
```
Decision for a player: their own rules first; then the rules of their groups (own groups, the groups mapped from their
server user group, `defaultGroup`, inherited groups); the most specific rule wins (exact > longer `prefix.*` > `*`),
deny wins a tie; wildcards never grant console-level nodes; no rule → the node's level (`Admin`: a group with
`"admin": true`, or the admin check of Kiln.Chat / Kiln.Admin, or with `kickBanIsAdmin` the KickBan right of their user
group from Kiln.Players).

The server user group of a player: `userGroupIds[UserGroupId]` if set, else the only `userGroups` entry of
`enshrouded_server.json` whose rights (canKickBan, canAccessInventories, canEditBase, canEditWorld, canExtendBase) equal
the player's (the game does not tell the group name; two groups with the same rights are ambiguous → no mapping).

## Editing (dashboard)
Tick thread; each edit writes the file (Kiln's comments regenerated, an admin's own kept at their keys) and posts `PermissionsChangedEvent` ("api"):
`SetPlayerNode(steamId, node, allow?)`, `AddPlayerToGroup`, `RemovePlayerFromGroup`, `SetGroupNode(group, node,
allow?)`, `SetGroup(group, admin?, inherits?)`, `RemoveGroup`, `MapUserGroup(userGroup, groups)`, `Reload()`.
Reads: `Nodes`, `Find`, `GroupsOf`, `UserGroupOf`, `IsAdmin`, `ServerUserGroups`, `ToJson()` (the whole model plus
the registered nodes), `FilePath`.

Read each edit back by the key it took (any thread, since 0.2.0-dev.33.23): `PlayerNode(steamId, node)` and
`GroupNode(group, node)` give the rule the edit wrote (true granted, false denied, null none; the player's or group's
own rule, not the decision: that is `Explain`), `PlayerGroups(steamId)` the groups `AddPlayerToGroup` put the player in
(`GroupsOf` adds the user group's, "default" and inherited ones), `Group(name)` a group's admin flag, inherited groups
and own rules (`PermissionGroupInfo`), `GroupNames` every group, `MappedGroups(userGroup)` what `MapUserGroup` wrote.

```csharp
Permissions.SetGroupNode("builders", "mymod.build.*", true);
bool? rule = Permissions.GroupNode("builders", "mymod.build.*");    // true
var vip = Permissions.Group("vip");                                  // null when there is no such group
bool? own = Permissions.PlayerNode(steamId, "mymod.fly");            // null: no rule of the player's own
```
