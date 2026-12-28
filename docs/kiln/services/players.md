# kiln.players: who is on the server

| Layer | File |
|---|---|
| C table | `native/core/abi/services/kiln_players.h` (`kiln.players` v1) |
| Native | `native/services/players/` -> `kiln/services/kiln-players.dll` |
| Symbols | `sigdb/symbols/server.d/players.json` (features `players.records`, `players.admin`, `players.singleton_map`) |
| Managed | `managed/services/Kiln.Players/` -> `kiln/host/Kiln.Players.dll` (static class `Kiln.Players`) |
| Test mod | `mods/tests/players-test/` |
| Evidence | `docs/re/players.md` |
| Progression | `kiln.progression` (level, experience, skill tree, skill points) is published by the same DLL: `docs/kiln/services/progression.md`; `Player.Progression` |
| State and actions | `kiln.playerstate` (gliding, swimming, health, buffs, eating, every action) is published by the same DLL: `docs/kiln/services/player-state.md`; `player.Is(...)`, `player.Snapshot()`, `PlayerStateChangedEvent`, `PlayerConsumeEvent` |

## Character display names (since 0.2.0-dev.32.23, mod API 0.2.47)

`Players.CharacterName(player.Entity)` reads the custom character name the player's game sent, not `Player.Name`
(the platform name). It runs on the server tick thread and returns null until a valid name is known. This is display
text, never an identity key; use the character/account identities below for saved data.

Native: `KilnPlayersApi.character_name(entity, buffer, capacity, required)` is appended at byte 112 (x64).
It composes the existing `kiln.items` custom-string reader, whose `items.names` sigdb/layout checks and guarded reads
own the game access. It validates UTF-8 and refuses controls, bidi controls and line separators. A truncated copy ends
between characters. `required` is the full byte length; capacity 0 with a null buffer can count. A supplied buffer is
cleared on failure. Results: `KILN_OK`, `KILN_ERR_BUFFER_TOO_SMALL` for a known but cut name, `KILN_ERR_NOT_FOUND`
for an unknown/invalid name, `KILN_ERR_UNAVAILABLE` without the reader/world, or `KILN_ERR_WRONG_THREAD` off the tick.
It reads at the call, without retaining pointers into the game's string table or substituting the roster's name.

The native row `players.character_name` reports its `kiln.items` / `items.names` dependency and reason. An older
native table makes the thin C# wrapper throw `KilnUnavailableException`; existing C# members are unchanged.
Host tests: `native/services/players/tests/character_name_test.cpp` and kiln-emf's `tests/character_name_test.cpp`.
The native reader tests cover whole-character cuts, malformed UTF-8, controls, dependency failures and thread rules;
managed wrappers were compiled, not run in a game. Joined-player behavior remains for the merged check.

## Invisible players (0.2.0-dev.32.37)

`Players.SetInvisible(player, true)` makes a player invisible to everyone, `false` lets go of the calling mod's hold;
`Players.IsInvisible(player)` says whether any mod or status holds them so. A status block does the same with
`"invisible": true` ([blocks.md](../modding/blocks.md#statuses)). Capability `players.invisible` (kiln.world and the
game's reflection). Server world only (a dedicated server or a host); on a joined client the server decides.

```csharp
Players.SetInvisible(player, true);   // gone from sight, for every client
// ...
Players.SetInvisible(player, false);  // this mod's hold ends; visible again when no other mod or status holds them
```

Kiln sets `Actor.defaultVisibleState` to false. The game sets the `Invisible` state every step and replicates `Hide`
to every client, including the player's **own**. The body, head, hair, armour, rings, shield and attached effects disappear,
and the player's sounds go quiet. The game restores body visibility when the last hold ends.

Held weapons and items on the back or hip are separate entities. Kiln hides them and their linked parts (including
both daggers of a pair) on the server every step so drawing or swapping an item keeps it hidden. On Kiln clients,
`ui.self_invisible` also hides attached items that mods show locally, including Dressed to Kill's hotbar copies.
Kiln restores only what it hid.

| | |
|---|---|
| Holds | one per mod (calling `true` twice is one hold) and one per status; the player is invisible while any is held |
| Ends | `SetInvisible(player, false)`; all of a mod's holds when it unloads; all holds on a player when they leave; a status's when it ends (its time, a removal, `breakOnAction`), at the holder's death, or when its mod unloads. Death does not end a mod's hold: that is the mod's choice |
| Takes effect | at the next server step; other clients see it with the game's next update of that player |
| Enemies | **not** affected: the game's AI does not read the state. For "enemies can't see you" add `Combat.Shelter(player)` (or a status's `"shelter": true`): enemies drop the player as a target, and no creature's hit lands |
| Hits, movement | unchanged: the player's "invisible" colliders are their normal ones |
| Name plate | still shown above the player for other players (the game draws it from its player list, not the body) |
| Flight, mounts | Kiln's character flight keeps its pose (only the drawing is off); a mount is its own creature and stays visible |
| Your mod's attachments | on Kiln clients, an entity you draw on a player is hidden with them when it has `VisualEquipment`, `Hide` and a `DespawnLink` to the player or to another such entity (up to 4 links). A client without Kiln shows it as your server side sets its `Hide`: the server can't tell it from anything else linked to the player (`VisualEquipment` is client-only). Kiln shows again only what it hid: a hidden one you show while the player is invisible is hidden again, and what you hide stays hidden after |

How it works and what was checked: `docs/re/player-state.md` "Invisible players".

## Per-slot gear visibility

Read `player.GearVisibility` on the world's thread. With `players.gear_visibility`, server mods can request
`player.HideGear`, `player.ShowGear` and mixed slot changes. Check the [result and save scope](player-state.md#per-slot-gear-visibility)
before relying on a change. Server readback cannot confirm client rendering. A real player's own Hide
settings no longer put a change back (since 0.2.0-dev.33.4): Kiln holds the slots you wrote in the server's
copy of those settings ([a player with a game client](player-state.md#a-player-with-a-game-client-since-020-dev334)).
`player.ReleaseGear(slots)` hands slots back to the player's own settings and stops restoring them on join.

## Auto-collect loose loot (since mod API 1.0.0)

The game's option "auto-collect loose loot" is each player's own: their client sends it with its input, and the server
draws loose drops near them (tree and rock drops among them) to them and takes them. A server mod can read it and
decide it (`player` is a player's `EntityId`; a lab bot is a player too):

```csharp
var now = PlayerStates.AutoCollectOf(player);             // null: not in game
if (now is { On: true })
    PlayerStates.SetAutoCollect(player, false);           // held until released
PlayerStates.ReleaseAutoCollect(player);                  // the player's own menu option decides again
```

- Kiln holds the choice in the server's copy of the player's settings, as it holds the Hide settings. The player's own
  menu and saved settings are not changed. It ends with `ReleaseAutoCollect`, the player leaving, the world stopping or
  the mod unloading; the last call decides. `AutoCollectOf(...).Held` says that a mod decides.
- The area-loot key still collects while it is held down, and drops already on their way may still arrive.
- What the game collects this way arrives as a `LootEvent` with `GameCollected` true. Cancelling it keeps the item out of
  the inventory, but the drop keeps following the player and the game asks again every step: to leave drops where they
  lie, switch the option off instead.
- Only the server needs this Kiln: every game client already sends the option. Not yet confirmed in a real game.

## Send a player their area again (since 1.0)
A player's game that froze for a while can lose what the server sent it, and the server does not send it again: a chest
that is only its glow, a door or an enemy that is there but not drawn. Walking away and back cures it.
`Players.ResendWorld(player)` does the same in place: for 300 ms the server sends that player only what is always sent,
so their game drops the rest, and then it sends everything near them again.

```csharp
if (Capabilities.Is("kiln.players") && Capabilities.Is("world.resend"))
{
    if (Players.SendRangeOf(player) is { Cut: true } range)
        Log.Info($"{player} is only sent what is within {range.NearMetres:0} m: their game is not keeping up");
    Players.ResendWorld(player);   // server, tick thread; false when there is no such player in game
}
```

- One runs per player at a time; a call while one runs adds nothing. The old range comes back after it, also when the
  mod unloads meanwhile, unless something else set another in between.
- `Players.SendRangeOf(player)` reads how far the game sends them things now: `Factor` (1 is the full range),
  `NearMetres`, `FarMetres` (0 when the game's distances are not known on this build), `Cut` and `Resending`. The game
  cuts the range of a player whose game is not keeping up.
- It is the server's work: a player without Kiln gets it too. `world.resend` says whether this build can.
- Town Portals (GreeneyeDS / Greeneye0, MIT) showed the way. Not yet seen in a running game.

## Revive a downed player (since 0.2.0-dev.33.23)

A player whose health reaches 0 goes **down**: the game marks them Dead and they wait, for a friend to hold Interact on
them (the game's revive) or for their own respawn at a Flame Altar or bed ("give up"). In a world of one only the
respawn is there.

**Any heal stands a downed player up on the spot.** The game's death program clears the Dead state at its next run
once the player's Health is above 0, whatever raised it: `Combat.Heal` or `Combat.SetHealth`, a block's `heals` effect,
the game's own heals. They get up where they lay, with that health. `Players.Revive` is the game's full revive outcome
on top of that: Health as a share of the maximum, a standing reviver's shroud time, body heat and oxygen copied to the
player (as the game's revive does), the reviver named, and the game's own RevivedPlayerEvent, so the game and other
mods see a revive, not a heal.

```csharp
if (Players.IsDowned(target))                       // the game's Dead state (PlayerStateId.Dead)
{
    var r = await Players.Revive(target, 0.5f, caster); // half their maximum health, credited to the caster
    if (!r.Ok) Log.Info($"no revive: {r.Reason}");
}

[Subscribe] void Down(PlayerDownedEvent e) { }      // went down (with its EntityDeathEvent)
[Subscribe] void Up(PlayerRevivedEvent e)           // back up where they lay
{
    // e.Kind: Revive (a friend held revive), KilnRevive (Players.Revive), Heal (any heal); e.Reviver for the first two
}
[Subscribe] void Home(PlayerGaveUpEvent e) { }      // gave up: respawned at their altar or bed

var downed = Players.ReviveTargetOf(friend);        // the downed player `friend` holds revive on now; None: nobody
```

| Member | What it does |
|---|---|
| `Players.IsDowned(player)` | True while the game marks the player Dead. False for anyone else and when it cannot be read |
| `Players.Revive(player, healthShare, reviver = None)` | The game's own revive outcome, as when a friend has finished holding revive, with no hold: Health = `healthShare` x maximum (at least 1) through the game's attribute system. A `reviver` in the world is named in the game's revive event; when it is a standing player (in the game, not downed) the player also takes its shroud time, body heat and oxygen, as the game's revive takes them from the player holding revive (a creature, or a downed player, may have none to give). The game then clears the downed state; `PlayerRevivedEvent` (kind `KilnRevive`) follows. Server, tick thread; capability `players.revive`, off with the reason when this build refused Kiln's revive program. The result (`PlayerReviveResult`: `Ok`, `Reason`, `Health`, `HealthMax`) comes about two steps later |
| `Players.ReviveTargetOf(reviver)` | The downed player `reviver` is holding revive on now; `None` when nobody (not holding revive, not a player, or it cannot be read). The game's revive state of the reviver (`Reviving`) and its interaction target, the one the game's revive program revives when the hold ends. Server, tick thread |
| `PlayerReviveResult.Reason` | Not downed (they respawned, were healed, or another revive came first), not a player in the game, the server world closed, or Kiln's program could not run |
| `PlayerRevivedEvent.Kind` | How they got up: `Revive` (the game's revive, a friend's hold), `KilnRevive` (`Players.Revive`, also a `revives` block effect), `Heal` (any heal). `DisplayName()` names it for players. `Reviver` is the friend or the reviver a mod named (None for a heal) |
| `PlayerGaveUpEvent` | They respawned: Kiln saw the game's respawn (the player's respawn sequence, or its teleport to their altar or bed) with no revive |

It runs on the server, so it works for every player in the world, the host of a hosted world too. `healthShare` is
more than 0 and at most 1 (`ArgumentOutOfRangeException` otherwise). Kiln sets no other limit: who may revive whom,
how often and at what cost is the mod's choice. A block's `"revives": { "health": 0.5 }` effect calls it for each downed
player it reaches (in its area or zone, or its own target, such as a projectile's hit), with the caster as the reviver,
whatever the delivery ([blocks.md](../modding/blocks.md)).

**Reading it back.** `Players.IsDowned` is the state `Revive` needs and ends; the result and `PlayerRevivedEvent` (its
`Kind`, `Reviver`, `Health` and `HealthMax`) say what a revive did; `Combat.TryGetHealth` reads the health after it. A
friend's revive in progress: `Players.ReviveTargetOf(friend)` is the downed player the friend holds revive on (the
reviver's interaction target in the game, while its revive state is `Reviving`). The game keeps each side's revive
state, so `PlayerStates.Is(p, PlayerStateId.ReviveReviving)` (the one holding revive) and `PlayerStates.Is(p,
PlayerStateId.ReviveGettingRevived)` (the downed one), and the attributes `ReviveTime` and `ReviveTimeLeft`, say how far
it is; after the fact, `PlayerRevivedEvent.Reviver` names who revived whom.

**How Kiln tells them apart.** A revive sends the game's RevivedPlayerEvent (`Revive`; `KilnRevive` when a
`Players.Revive` started for that player with that reviver). A respawn is the game's respawn sequence (`Player_Respawn`,
1.75 s), which teleports the player to their altar or bed (kiln.gameplay's
`TeleportEvent`). Kiln decides `PlayerGaveUpEvent.WindowSteps` steps after the player's `PlayerRespawnEvent` (the downed
state cleared): a revive in that time is a revive (posted when it comes); else the respawn sequence seen when they were
back or in that time, or a teleport from the moment they went down, is a give-up (`PlayerGaveUpEvent`); else it was a
heal (`PlayerRevivedEvent` of kind `Heal`). The limits: a respawn whose sequence Kiln cannot read (it reads it from
kiln.playerstate) and whose teleport comes after the window reads as a heal; a mod that teleports a downed player
and then heals them reads as a give-up; a downed player who leaves the game gets neither. Heals and give-ups need
kiln.gameplay's teleport events; without them only revives are posted.

In a unit test, `KilnHarness.Combat.Revive(player, health, reviver)` plays a friend's revive, `Combat.Heal` or
`KilnHarness.Combat.Respawn` a heal, and `KilnHarness.Combat.GiveUp(player, health)` a respawn. `IsDowned` reads the
kit's dead state; `Players.Revive` is offline in the kit (it needs kiln.abilities' programs), and `ReviveTargetOf` reads
nobody.

How it works: Kiln runs an Impact program at the player (`managed/services/Kiln.Abilities/Revive/programs/revive_player.kimp`)
with the same natives as the game's revive program after its hold: still Dead and Health below 1, then Health =
HealthMax x share (`setAttribute`), a standing reviver's attributes copied, `SendRevivedPlayerEvent(target, reviver)`. It runs in
the game's `impact_simulation` program on the server step, as the game's revive does; a respawn, a heal or another
revive that came first makes it stand down ("not downed"). Details and the race with a give-up: `docs/re/combat.md`
"Revive". The pets' revive (the Gate's pet work) is a different thing: this is players only.

## What you get

`Player` (a record, as of the start of the current server-world step):

| Property | Meaning |
|---|---|
| `Entity` | the player's entity: **1..16** on this build (= slot + 1); stable while they stay, reused after they leave |
| `Name` | the platform name, as the chat and the game log show it |
| `SteamId` | SteamID64 (from the game log); 0 when unknown |
| `IsAdmin` | the game's own admin bit (it gates the admin client's actions). `IsAdminKnown` says whether it was readable. A decision on a write by it waits for the row `players.admin_rights` (0.2.0-dev.32.9: EMF's admin commands and `/talents grant` do) |
| `Position` | `WorldPosition?` in metres (x east, y up, z north) |
| `Permissions` | the user group's rights: `KickBan`, `AccessInventories`, `EditBase`, `EditWorld`, `ExtendBase`, `ReceiveExp` (`Can(...)`) |
| `State` | `Joining`, `InGame`, `Leaving` |
| `IsInGameplay` | (since 0.2.0-dev.32.17) the player's game finished loading and plays: the game's own `PlayerInput.fromClientIsReadyForGameplay`, read each server-world step. A player is `InGame` (has an entity) while their game is still loading; this says when they play. `IsInGameplayKnown` says whether it was read (in-game players of the records source, while the row `players.gameplay` is on: `Players.InGameplayAvailable`). No event fires when it changes: poll it |
| `Slot`, `UserGroupId`, `AccountId`, `Handle`, `JoinedStep` | raw game data (see `docs/re/players.md`) |
| `CharacterId` | the game's id of the character this player plays; per-character data: [character-data.md](character-data.md) |

For "is this player a server admin" use `Can(PlayerPermissions.KickBan)` (the `Admin` group of
`enshrouded_server.json` has it); `IsAdmin` is the game's separate admin-client bit.

## C#

Reference the assembly like any service (never ship it):
```xml
<ProjectReference Include="../../../managed/services/Kiln.Players/Kiln.Players.csproj" Private="false" ExcludeAssets="runtime" />
```

```csharp
using Kiln;

public sealed class Greeter : Mod
{
    public override void OnLoad()
    {
        if (!Players.Available) { Log.Warn("kiln.players is unavailable on this build"); return; }
        foreach (var p in Players.All) Log.Info($"already here: {p} at {p.Position}");
        Players.Joined += p => Log.Info($"{p.Name} joined (steam {p.SteamId}, admin rights: {p.Can(PlayerPermissions.KickBan)})");
        Players.Left += p => Log.Info($"{p.Name} left from {p.Position}");
    }
}
```

Code that does the same for everyone who is in game, however they got there, needs no pass of its own over `All`
(since 0.2.0-dev.31.33; Living Legends #28, where a mod polled `All` because `Joined` missed the players of a hot
reload):

```csharp
Players.JoinedOrPresent += p => Greet(p);   // Ada and Bob, in game at a hot reload: at the next step; then each join
```

| Member | Threads | Notes |
|---|---|---|
| `Players.Available`, `Source` | any | `Source`: `Records` (full data), `GameLog` (fallback on an unknown build: names, Steam ids, join/leave, positions; no account, group or admin bit), `None` |
| `Players.All` / `Connected` / `Count` | any | in-game players / every connection (joining, leaving too) / in-game count |
| `Players.Find(string)` | any | exact name, then case-insensitive (ASCII); an in-game player wins |
| `Players.Find(EntityId)`, `FindBySteamId(ulong)`, `IsPlayer(EntityId)` | any | null / false when absent |
| `Players.PositionOf(EntityId)` | tick thread: live; other threads: last step's | null if not a player in game |
| `Players.Joined`, `Players.Left` (`Action<Player>`) | subscribe on the tick thread from your mod's code | raised on the tick thread at the start of the step after the change, inside your mod's tick: an exception counts as a fault of your mod. Dropped when your mod unloads. No `Joined` for players already in game when you subscribe (use `JoinedOrPresent`) |
| `Players.JoinedOrPresent` (`Action<Player>`, since 0.2.0-dev.31.33) | as `Joined` | every player in game, once: first those already there when you subscribe (a hot reload, a late start, a hosted world its player reached first), at the start of the next step, then each join. A join the pass covered is not raised again; a player who leaves and comes back is. Each handler gets its own pass. The pass is the opt-in: `Joined`, `Left`, `PlayerJoinedEvent` and Kiln's other events (base visits too) never replay |
| `Players.LanguageOf(EntityId)` (since 0.2.0-dev.33.23) | any | the game language the player's Kiln game reported (`"de-de"`), or null: [below](#a-players-game-language) |
| `Players.Diagnostics.Status`, `RawSlot`, `ProbePosition`, `ReplayLog` | see XML docs | for tests and dashboards |

Unavailable service: `All`, `Find`, ... and subscribing throw `NotSupportedException`; check `Players.Available`.

On a joined client (`Client.IsRemote`) `Players.Available` is true, but the player records are the server's: `All` is
empty there (seen in game on 0.2.0-dev.33.36), and `Connected`, `Count` and `Find`, which read the same records, find no
one. A `both` mod's `Context.Tick` handlers run on a joined client too, on the client world's steps
([which world drives the mods](../modding/lifecycle.md)): guard server work with `if (Client.IsRemote) return;` rather
than with `Players.Available`.

## A player's game language

Since 0.2.0-dev.33.23 (mod API 0.2.71; More Spells, sailia). `Players.LanguageOf(player)` is, on the server, the language
of that player's game texts as their Kiln game reported it: a lower-case game key such as `"de-de"`, `"fr-fr"`, `"pt-br"`
(the client's `Game.Language`). Answer each player in their language with it:

```csharp
Commands.Register("spells", ctx =>
{
    var language = Players.LanguageOf(ctx.Source.Player) ?? "en-us";
    ctx.Reply(TextIn(language, "spells.hint"));   // the mod's locales/<language>.json, English as the fallback
});
```

Null when there is no such report: the server's own console (`EntityId.None`), a player whose game has no Kiln or a Kiln
older than 0.2.0-dev.33.23, a lab bot, and a player before their game's handshake (a few seconds after they connect). A
game sends `"en-us"` until its interface has drawn a frame and sends its language again within 10 seconds of a change.
In a world a player's game hosts (single player, a co-op host), the server runs in that game: the host's own player
(`Game.IsHostPlayer`, once its character is in the world) reads that game's `Game.Language`, current at once; the players
who joined read what their games reported. The value is the client's word, and only a language key gets through (2 to 12
letters, digits and `-`; anything else reads as null): use it to choose texts, never to decide what a player may do. Any
thread.

On the wire it is the handshake property `kiln.language` in the client's HELLO ([network.md](../network.md#join-handshake-and-mod-sync)).

## Identity: `PlayerRef` from a player
Kiln.Players supplies the players for the identity types of [modding/contract.md](../modding/contract.md)
(`managed/services/Kiln.Players/PlayerIdentity.cs`). It is started by the first service tick, also when no loaded mod
references Kiln.Players, so these work **from the first tick, not in `OnLoad`**:
```csharp
PlayerRef me = (PlayerRef)player;                  // any thread; the snapshot's session (offline while joining or leaving)
PlayerRef who = PlayerRef.Of(entity);              // tick thread; None when the entity is not a player in game
PlayerRef now = who.Resolve();                     // tick thread; the same person with their current session
bool on = who.IsOnline;                            // tick thread; false for an earlier session
PlayerRef p2 = (PlayerRef)talentHolder;            // also from a TalentHolder (Kiln.Skills) and a QuestHolder (Kiln.Quests)
```
- The session entity carries a stamp made from the connection handle's generation and the step the player joined. A
  ref of an earlier session is not `IsOnline` after the slot is reused, also when the same person comes back, and
  `Resolve()` gives the new session. Use `IsSamePerson` to compare people across sessions.
- The holder conversions check the person: a holder whose entity now holds someone else gives the holder's offline
  ref, not the newcomer.
- With kiln.players off, `Of` and `Resolve` throw `KilnUnavailableException("identity.players")`, and `IsOnline`
  `identity.entities`. kiln.log at start: `kiln.players: identity.players and the players' entity source supplied`.
- Entities that are not players are answered by Kiln.Items' and Kiln.Spawn's sources ([modding/contract.md](../modding/contract.md)).
- Works on a test server, with simulated players (game-log replay, where the handle is 0 and the join step alone
  separates sessions). Not run with a real player: the handle generations of real joins are unchecked.

## Kick and ban (dev.27)
```csharp
KickResult r = await Players.Kick((PlayerRef)player, "Be nice.");     // server, tick thread
BanEntry b = Bans.Add((PlayerRef)player, "Griefing", TimeSpan.FromDays(7));  // by Steam id; kicks within a second if in game
Bans.Add(76561190000000000, "Cheating");                              // someone who is not here
Bans.Remove(76561190000000000);                                       // unban (by Steam id or account id)
foreach (var e in Bans.All) Log.Info($"{e.SteamId} {e.Name}: {e.Reason} until {e.Until}");
[Subscribe] void OnLogin(PlayerLoginEvent e) { if (!Allowed(e.SteamId)) { e.Reason = "Whitelist only."; e.Cancel(); } }
```
| Member | What |
|---|---|
| `Players.Kick(PlayerRef, reason)` | `Task<KickResult>` (`IKilnResult`): a Kiln client gets the reason (its overlay shows it) and 1.5 s later the game's login failure; a vanilla client the login failure at once (the game's Generic error, 5). `Ok` false: the player is not in game, or the game's kick call failed. `PlayerKickedEvent` follows. A kick is not a ban |
| `Network.Kick(NetPeer, reason)` (Kiln.Network) | the same for a connection, also before its player exists (from `NetClientHandshakeEvent`) |
| `Bans.Add(PlayerRef / steamId, reason, duration?)`, `Bans.Remove(id)`, `Bans.All`, `Bans.Find(id)` | Kiln's ban list, apart from the game's own: `kiln/data/kiln-players/bans.json` (the server's Kiln data, for every world it runs). An entry names a Steam id and, for a player banned while online, the game's account id (`Player.AccountId`); a connection that names either is refused. `PlayerBannedEvent`, `PlayerUnbannedEvent` |
| `PlayerLoginEvent` (cancelable) | once per connection, when it first names its player (account id or Steam id): `Name`, `SteamId`, `AccountId`, `Entity`, `HasKiln`, `Reason`. Cancel refuses it the way a ban does. Not posted for a banned player |
| `/kick <player> [reason]`, `/ban <player\|steamid> [30m\|12h\|7d] [reason]`, `/unban <id>`, `/bans` | Kiln's admin commands (level Admin, nodes `kiln.command.kick`, `.ban`, `.unban`, `.bans`) |

How it works: Kiln.Network (which references Kiln.Players) fills the kick at its start and checks every connection on
its server tick (about once a second): once a connection names an account id (the player record's, `kiln.net`) or a
Steam id (Kiln.Players), a ban or a `PlayerLoginEvent` refusal sends Kiln's REJECT and the game's login failure through
the same path as the refusal of clients without Kiln ([../network.md](../network.md)). A vanilla client that proves
nothing is held at the gate while that happens; a Kiln client is not held and may stand in the world for a second or
two before it is refused. Capabilities `players.kick` and `players.bans` (reported by Kiln.Network: they need kiln.net,
the sigdb feature `net.kick` and a process that serves clients). Errors: a none player, an empty reason or one over
200 characters, a ban without a Steam id or with a duration that is not positive throw `ArgumentException`; off throws
`KilnUnavailableException`; a broken `bans.json` is left alone, logged, and refuses new entries until it is fixed.

Tested: `managed/tests/Kiln.Players.Tests/PlayerAdminTests.cs` (the list on disk, the error rule, the kick seam),
`managed/tests/Kiln.Network.Tests/PlayerGateTests.cs` (a banned account refused once it is named, a login handler's
refusal, REJECT then the login failure for a Kiln client, the Generic login error, the event); a lab with
`mods/tests/kick-test` and `tools/nettest/kicktest.py` (fake clients: a Kiln client gets the REJECT with the reason and
is dropped after 1.5 s, one without Kiln at once; `/ban`, `/bans`, `/unban` through the console folder and
`bans.json`). Lab peers have no player record, so a ban and the login event have not refused a real connection yet.
Not run with a real player: whether the login failure takes a player who is already in the world out of it (the game
was seen to obey it only during the join, [../../re/network.md](../../re/network.md)), and what the game's dialog says
for the Generic error. Guided checks `kick-test/players.kick`, `players.kick.after`, `players.ban`, `players.ban.after`.

## The contract (dev.27)

Kiln.Players follows [the API contract](../modding/contract.md). `Players` and `Progression` are `[ServerOnly]`.

- **Capabilities.** `kiln.players`, `kiln.progression`, `kiln.playerstate` (the core's rows) and the sigdb features
  each serves, lowered at Kiln.Players' start (the first service tick) when that table is missing;
  `players.positions` (managed, session: `Players.PositionOf` works now, pending without a server world);
  `players.aim` (reported with them); `players.kick` and `players.bans` are Kiln.Network's rows (above);
  `players.admin_rights` (0.2.0-dev.32.9, reported by the native kiln.players at its start): whether the game's admin bit
  may decide a write. `players.admin` reads and reports the bit; EMF's admin commands and mod messages and
  `/talents grant` give admin rights by it only while `players.admin_rights` is on. A mod that lets `IsAdmin` choose a
  write can ask `Capabilities.Is("players.admin_rights")` the same way.
  `players.gameplay` (0.2.0-dev.32.17, reported by the native kiln.players): pending until the first server-world step,
  then on when the build's reflection has the one-byte `PlayerInput.fromClientIsReadyForGameplay` and the player records
  passed their checks; off (with the reason) otherwise, and then `IsInGameplayKnown` stays false.
- **Errors.** Without kiln.players the reads (`All`, `Connected`, `Count`, `Find`, `FindBySteamId`, `IsPlayer`,
  `PositionOf`, `Joined`, `Left`) throw `KilnUnavailableException` naming `kiln.players`; `PositionOf` without
  positions names `players.positions`; `Progression`'s calls name `kiln.progression`. All three are
  `NotSupportedException`s, as before, with the same sentences. **Not changed:** a kiln.players table that answers
  "unavailable" (no source on this build) keeps a plain `NotSupportedException`.
- **Results.** `ProgressionResult` implements `IKilnResult` (`Reason` null when `Ok`; the record's own `Reason` keeps
  its text). `KickResult` already did.
- **Identity.** `Players.FindPerson(PlayerRef)` finds a person's current session (a slot's entity id goes to the next
  player who joins, so an id kept from an earlier step can name someone else); `person.Progression` and the other
  `Player` members then act on that session.
- **Events.** `PlayerProgressionChangedEvent` (new) for a Kiln progression request that changed experience
  (`Experience`) or skill points (`SkillPoints`), posted when the request completes, before the caller's task
  continues, only for what the request itself changed (from the value read right before it applied, plus what it
  granted or the value it set: the game's own gains in the two steps until completion are not in it), and only while
  the player it was made for is still there (another player in the same slot gets nothing); levels and nodes keep
  `PlayerLevelChangedEvent` and `PlayerSkillsChangedEvent`. Through the contract's
  change notices ([contract](../modding/contract.md#3-change-events)).
- **Threads.** The reads of `Players` and `Progression.Get`/`Status` are `[AnyThread]` (kiln.players answers from the
  last step's snapshot); `FindPerson`, `UnlockedNodes` and the lab diagnostics that read game memory are
  `[TickThreadOnly]`.
- Tested offline: `managed/tests/Kiln.Contract.Tests/PlayersContractTests.cs` and the conformance rules.

## C (native plugins)

```c
#include "services/kiln_players.h"
static const KilnPlayersApi* players;
static void KILN_CALL on_player(const KilnPlayerEvent* e, void* user) {
    /* tick thread, Pre */
    if (e->kind == KILN_PLAYER_JOINED) { /* e->player.name, .entity, .steam_id, .position ... */ }
}
static void KILN_CALL on_ready(void* user) {
    players = (const KilnPlayersApi*)api->service((KilnStr){KILN_PLAYERS_SERVICE, 12}, 1);
    if (players) players->subscribe(owner, &on_player, NULL, &handle);   /* unsubscribe(handle) before unloading */
}
/* anywhere: */
KilnPlayer list[16]; uint32_t n = 0;
players->list(KILN_PLAYERS_LIST_IN_GAME, list, 16, &n);
```
There is no native `Permissions.Has`. That check is the `permissions.json` node check, not the `KILN_PLAYER_CAN_*`
bits on `KilnPlayer` (those are the game's user-group rights). The decision is the managed store: a node's default
level, including a node a mod registered in this process, the rules last read from `permissions.json` (and edits made
in memory), and the subject's groups and admin facts. There is no call from a native service into that store. A
native reader of the file would miss an in-memory grant or a node registered as everyone, and could allow a node
`Permissions.Has` denies.

`list`, `get`, `find_name`, `find_steam_id`, `events`, `status` read the last step's snapshot from any thread;
`position` reads live on the tick thread; `raw_slot` and `probe_position` are tick-thread diagnostics; `events(after,
...)` replays the ring of the last 64 events (for pollers). `KilnPlayer` is frozen in v1 (arrays are packed at
`sizeof(KilnPlayer)` = 224). Since 0.2.0-dev.32.17 `flags` may carry `KILN_PLAYER_HAS_GAMEPLAY` (the ready flag was read
this scan) and `KILN_PLAYER_IN_GAMEPLAY` (the player's game plays), for in-game players of the records source while the
row `players.gameplay` is on; an older kiln.players never sets them, so test `KILN_PLAYER_HAS_GAMEPLAY` first.

## How it works

- At startup the service hooks the engine's `RegisterSingleton` (runs only while a world is set up) and keeps the
  server world, `ServerPlayers` (the game server's 16 player records) and `BasicPlayerInfos`. At the first step it
  checks them against the world's singleton map and the game server's world pointer; any mismatch turns the records
  off (log fallback), never a guess.
- Every step (Pre, ~2 us on an empty server) it copies the 16 records under an SEH guard, reads names, permissions,
  account ids, the admin bit and positions (`GetEntityTransform`), adds Steam ids from the log tracker, diffs against
  the last step (joined: the record is in game and the entity exists; left: it no longer is, or the slot changed
  hands) and publishes the snapshot.
- The log tracker follows the game's join/leave lines from the core's game-log mirror (wording in
  `docs/re/players.md`). It is the only source of Steam ids, and the whole player list when the records are not found.
- Fail-soft: an unknown build loses the records feature (log fallback), a missing mirror loses Steam ids, a missing
  `GetEntityTransform` loses positions; with neither records nor the log the service does not register. Every read of
  game memory is guarded; a faulting native subscriber is removed.

## Kiln.Admin

`ops.players` -> `Players.All` (`Entity`, `Position`; `health`/`healthMax` are the live Health attribute through
kiln.combat, the same read as the `health` op; a player character has no `NetworkHealth` component, its replicated
vitals are `NetworkPlayerAttributes`, the fallback without kiln.combat),
`is_player` -> `Players.IsPlayer`, name/Steam lookups for any op that takes a player. Kick is not in v1 (see the RE
notes).

## Testing

```sh
export KILN_OUT=<build dir>
dotnet build mods/tests/players-test -c Release -o $KILN_OUT/mods/players-test --artifacts-path $KILN_OUT/dotnet
tools/deploy-server.sh ~/srv/enshrouded/labs/<lab> --policy any
tools/lab/lab.sh start <lab>; grep players-test ~/srv/enshrouded/labs/<lab>/kiln/logs/kiln.log
```
The test mod checks everything that needs no client (empty lists, every raw record free, lookups, threads, the
position path against kiln.world, the log tracker on real join/leave lines in file and mirror form) and prints
`players-test: N PASS, M FAIL`. Leak check: `echo "reload-test players-test 3" > kiln/control/rt.cmd`.

**Simulation (labs only).** `KILN_PLAYERS_SIMULATE='kiln\mods\players-test\fixtures\join-leave.log' tools/lab/lab.sh
start <lab>` makes the service ignore the records and replay that file (game-log lines, relative to the server folder
or a `Z:\...` path) into its live log tracker, one line per step after the 50th: two players join and leave through
the real event path, and the test mod checks what its handlers got. The service logs a `SIMULATION` warning and
`Players.Diagnostics.Status.Simulated` is true. Never set it on a real server.

**Identity.** `players-test` checks `PlayerRef` and its stamps in every run. With
`KILN_PLAYERS_SIMULATE='kiln\mods\players-test\fixtures\slot-reuse.log'`, Alder joins slot 0 and leaves, Birch takes
slot 0, Alder rejoins into slot 1: the first session's ref is not online after the reuse, the two players are not the
same person, and `Resolve` gives Alder's new session. `mods/tests/players-test/autostart/` is a separate mod
(`players-autostart-test`) that references only Kiln.Api: `PlayerRef.Of` throws `identity.players` in its `OnLoad`
and answers from its first tick, so Kiln.Players was started without a mod asking for it. Unit tests, no game:
`managed/tests/Kiln.Players.Tests`.

## Client checklist (needs a joined player)

1. `Players.All` lists them with the right name, entity 1, `Permissions` of their group, `State InGame`, a position
   that matches the game's `Player EntityId 1 teleported From (...)` line; `Joined` fires once, at the
   `logged in with Permissions` line; `Left` once at `Remove Entity for Player`.
2. `SteamId` equals the `[online] Added peer ... (steamid:...)` id; compare `AccountId` with it (open question: id64 or
   a hash).
3. Join with each user-group password (Admin, Friend, Guest, Visitor): `UserGroupId` and `Permissions` per group;
   `IsAdmin` for each (does anything set the game's admin bit on a dedicated server?).
4. Two players, one leaves and rejoins: the slot and entity are reused, `Joined`/`Left` pair up, `Handle` changes
   generation. The first session's `PlayerRef` is not `IsOnline`, `Resolve()` gives the new session, and the stamp's
   generation bits changed.
5. Shutdown with a player on: `Left` fires.

## Gender and voice pack (covered: typed reads, checked for 0.2.0-dev.32.12)
A character's gender and voice pack are the game's `keen::ecs::CharacterSetup` component: `gender` (`keen::Gender`:
`Female` 0, `Male` 1) and `voicePackId` (`keen::VoicePackId`, a `HashKey32`: `voicePackId.value` is the 32-bit hash naming the voice pack resource), with the
preset, hair, beard and colours after them. Kiln.Game generates it as `Ecs.CharacterSetup` (`Ecs.Gender`), from the
running build's reflection and checked at first use, so no new API is needed:
```csharp
// server or host (tick thread): any player's character
if (Ecs.TryGet(player.Entity, out Ecs.CharacterSetup cs))
    Log.Info($"{player.Name}: {cs.gender}, voice pack 0x{cs.voicePackId.value:x8}");

// a game client, a joined one too (inside a Kiln task or on the tick): the local player's character in the client world
var me = WorldConcurrent.Open(Client.LocalPlayer, WorldKind.Client);
if (me.IsOk && WorldConcurrent.Read<Ecs.CharacterSetup>(me.Value, "CharacterSetup") is { IsOk: true } read)
    Log.Info($"I play a {read.Value.gender} character");
```
- Every committed reflection dump (servers 26430253 and 27054986, clients 26430625, 27054636 and 27063612) has the
  component with that layout, and the client world holds it for the local player (the client programs
  `local_player_ui_render_setup` and `render_equipment_models_ag2` read it there):
  `tools/sigport/tests/test_client_reads.py`. Not yet read in a running client.
- Which voice pack a hash names, and what a mod plays for it, is the mod's data (Quick Deposit and Town Portals keep a
  table of the ten packs); Kiln does not ship one.

## On a joined client: what else is there (0.2.0-dev.32.12)
`Players` is the server world's list: on a client that joined someone else's server there is no server world, and `Players`
is empty (the client's own list of the others is below). What a joined client can read instead:
- **Your own character** (since 1.0): `Client.TryGetCharacter(out var me)` gives the character this player plays, its
  `me.Id` (the game's CharacterId, the same on every server and world and after a rename, so it is the key to keep the
  player's own data under; a copy of a character is a new one) and `me.Name`. It is read from the main menu's selection, so
  it works on any server, a vanilla one too. False in the menu and while loading, on a dedicated server and on a game build
  Kiln has not measured (capability `characters.local`). Not yet tried in a running game. Kiln follows the menu's selection
  only when an installed mod uses this call; a native mod calls `local` of `kiln_characters.h` once at its start, before
  the player picks a character. The first such mod added while you are in a world gets the character the next time you
  enter one from the menu.

  ```csharp
  if (Client.TryGetCharacter(out var me))
      _file = $"progress-{me.Id:N}.json";   // one file per character, whatever server it plays on
  ```
- **Time of day:** `ClientTime` ([time.md](time.md#on-a-game-client-the-clients-own-clock-since-020-dev3212)).
- **The other players** (since 1.0): `Client.TryGetOtherPlayers(out var others)` lists everyone else in the game as
  this client knows them, hosting or joined, a server without Kiln too (capability `characters.client_players`, any
  thread). Each has `Entity` (the same id in the server's world), `Name`, `IsLoaded` and `Position`; `DisplayName` is
  never empty. The list is as of the client world's last step. Kiln reads it only when an installed mod uses this call (a
  native mod: from its first call of `client_players` on, so the first answer comes a step later).

  ```csharp
  if (Client.TryGetOtherPlayers(out var others))
      foreach (var friend in others)
          Log.Info(friend.Position is { } at ? $"{friend.DisplayName} at {at.X:0}, {at.Z:0}" : $"{friend.DisplayName} is far away");
  ```

  **What is missing for a player far away.** The client only has a character the server sends it. For a player without
  one, `IsLoaded` is false, `Position` is null, and `Name` is the one this client saw since it entered the world, or ""
  when it never did. Where the line is, and whether the game's servers send far players at all, is not measured; the
  game's own map markers read the same list. A mod that needs every player's position everywhere sends it from its server
  side ([network.md](../network.md)). Not yet tried in a running game.
- **What a loaded character carries** is in the client world under the same entity: `CharacterSetup`, `RenderTransform`
  and the rest of its components, with `WorldConcurrent.Read` or a client-world program
  ([world.md](world.md#client-world-programs-since-020-dev29)).
- **Creature templates:** `WorldConcurrent.Template(entity)` reads an entity's template GUID in any world, the client
  world too; `GameData.Templates.Get(guid)` names it. The client's own programs read creatures' template data
  (`player_camera_control`: `other_tpl Enemy01BehaviorState`), so client-world creatures carry their template. Not tried
  in a client.
- **Steam ids of the other players:** not readable on a joined client. The client's `BasicPlayerInfos` entries carry an
  account field whose relation to the SteamID64 is an open question ([docs/re/players.md](../../re/players.md)); proving
  it needs a client with two real Steam accounts.
- **The local player's knowledge and quests:** since 0.2.0-dev.33.17 a joined client can ask its own journal:
  `LocalJournal.Watch(queries)` reads requirements through the client's own journal code, against the knowledge copy
  the client keeps from what the server sends ([knowledge.md](knowledge.md#the-journal-on-a-joined-client-since-020-dev3317)). Read-only. The rest of kiln.knowledge (grants, the maps, events) stays server-side.

## The ranged hand

Since 1.0, check `Capabilities.Is(Client.RangedWeaponCapability)`, then call
`Client.GetRangedWeapon(player)` on the game's main thread, for example in `Client.Tick`.
Pass `Client.LocalPlayer` or the `Entity` of a loaded friend. The result has four useful answers.

* `Known` is false for an unloaded player, an unreadable hand, a call off the client
  thread or a dedicated server. `Step` is then `Unknown`. Wait for a reading before
  putting a preview back.
* `InHand` tells you whether the character holds a ranged weapon, including quick aim.
* `Kind` is `Bow`, `Staff`, `Wand` or `None`. `Item` is the item id in hand or `ItemId.None`.
* `Step` follows the game's action through `Holster`, `Aim`, `AimAndCharge`, `Fire`
  and `FireEaseOut`. A weapon selected on the bar can still be in hand at `Holster`.

`Client.RangedWeaponChanged` passes the player id and the new reading. Subscribe once
and use the getter for players already present. There is no replay. A player becoming
readable, changing weapon or changing step produces a reading. Losing sight of the
player, travel or leaving the world ends that observation with one unknown reading.
A new occupant of the same id starts afresh. Kiln disconnects an unloaded mod and
removes a handler that throws five times in a row. With no listeners there is no scan.

The handler runs on the main thread before that frame's client programs, even between
simulation ticks. For you, Kiln takes the result of this frame's prediction when present.
The matching server update produces no second event. For a friend, the first possible
frame is the one whose client step sees the server's update. There is no extra frame
of waiting in Kiln. The server can correct a prediction. Several changes before one
client step give you the final reading.

This works solo, hosting or joined, including with a 33.x server or a server without
Kiln. There are no mod messages. An older client keeps its existing API. A dedicated
server reports `characters.ranged` as client only. See the [bow preview example](appearance.md#hide-a-bow-preview-while-a-weapon-is-in-hand).
The timing above comes from game code. Nobody has measured the gap between the event
and the visible model on either player's screen yet.

## In a game client (hosted worlds)
- Only the server world's `ServerPlayers` / `BasicPlayerInfos` are used: a client also registers `BasicPlayerInfos` in
  its own client world, and the RegisterSingleton hook ignores worlds whose kind is not 0.
- Each hosted game is a server-world session. When the game closes the world (back to the main menu), everyone still
  in game gets a `LEFT` event at that moment, and the singletons and validation are dropped. The next world's first
  scan validates its own (`players: world ... (server world: yes)` once per session). On a dedicated server nothing
  of this runs: one world for the whole run.
