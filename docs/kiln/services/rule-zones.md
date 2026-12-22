# Rule zones and altar classes (Kiln.Rules, since 0.2.0-dev.32.16)

A mod marks areas of the world with rules, each a switch: **no building** (placing, dismantling, picking props up: the
hammer's undo is a dismantle), **no terraforming**, **no glider**, **no respawn here** and **visitors only** (players may
interact but not take). Exemptions are by permission group, permission node, admin or SteamID, and the host of a hosted
world is always exempt. Where zones overlap, the **smallest decides, and of two the same size the newest**. The zones are
kept with the world. What a zone says is the mod's choice (mechanism, not policy): Kiln has no default zone or rule.

A mod also marks a Flame Altar with an **altar class**: players who are not exempt cannot fast travel to it.

```csharp
if (!RuleZones.Available) return;    // Available also starts the service: ask it in OnLoad
var r = RuleZones.Set("spawn-hub", new RuleZone
{
    Name = "Town square", Shape = ZoneShape.Cylinder, Center = new(3800, 835, 1430), Radius = 40, Min = new(0, 800, 0), Max = new(0, 900, 0),
    Rules = ZoneRules.NoBuilding | ZoneRules.NoTerraforming | ZoneRules.NoGlider | ZoneRules.VisitorsOnly,
    Exempt = new RuleExemptions { Groups = ["admin", "builders"] },
});
// a market inside the town: a smaller zone with no rule lifts the town's rules inside it
if (r.Ok) r = RuleZones.Set("market", new RuleZone { Shape = ZoneShape.Box, Min = new(3790, 830, 1420), Max = new(3810, 850, 1440) });
if (!r.Ok) Log.Warn(r.Reason!);    // RuleUnavailable names the row that is off
```

```csharp
[Subscribe] void OnRefused(RuleZoneRefusedEvent e) => Log.Info($"{e.Player}: {e.Rule} in {e.Zone.DisplayName} ({e.Action})");
```

Server side (a dedicated server, or a game that hosts), tick thread. A game joined to a server has no zones of its own
(capability `wrong-side`): the server's Kiln enforces them, for players with Kiln and without.

## Members

| Member | What |
|---|---|
| `RuleZones.Available` | capability `rules.zones` (below). The first call starts the service (kiln.saves too) and takes up the world's saved zones: a mod that sets zones asks it in `OnLoad` |
| `RuleZones.AvailableRules` | the rules a zone can hold here: those none of whose rows is off (a rule whose hooks are still being installed counts) |
| `RuleZones.Set(key, zone)` | sets the calling mod's zone `key` (1 to 100 characters, the mod's own name), replacing the one it had (a replaced zone keeps its place in the order). Ok, `RuleUnavailable` (a rule's row is off: the reason names it; nothing changed), `NoAltar`, `TooMany` (1,024 per world), `ModUnloaded` (below) |
| `RuleZones.Remove(key)`, `Get(key)` | the calling mod's zone; `NotFound` / null when it has none; `Remove` answers `ModUnloaded` (below) |
| `RuleZones.All` | every mod's zones, in the order they were made |
| `RuleZones.At(position)` | the zone that decides there (`RuleZoneInfo`), null for none |
| `RuleZones.RulesFor(player, position)` | the rules that apply to that player there: the deciding zone's enforced rules, `None` when exempt |
| `RuleZones.LastAllowedRespawn(player)` | where the player last respawned with no zone refusing it (kept with the world, by SteamID) |
| `RuleZoneInfo` | `Key`, `Owner`, `DisplayName` (the name, else the key), `Zone`, `Active` (its mod is loaded and its area known), `Enforced` (the rules that hold now), `Reason` (why not active, or which rules wait and why), `Min`/`Max` (its box now), `Volume`, `Order` |
| `RuleZoneRefusedEvent` | a rule stopped a player: `Player`, `Zone`, `Rule`, `Action`, `Position`, `MovedTo` (a respawn) |
| `PlayerRuleZoneChangedEvent` | the zone deciding where a player stands changed (checked four times a second): `Player`, `From`, `To`, `Rules` (those that apply to the player) |

A bad value (an empty key, a box with no size, an unknown rule, a non-finite position, an empty group name) is an
`ArgumentException` naming it; a capability that is off is a `KilnUnavailableException`; what the server decides is a
`RuleZoneResult` with `Ok` and `Reason`.

A call of `RuleZones.Set` or `Remove`, or of `AltarClasses.Set` or `Remove`, from a mod that already unloaded (its own
thread, a timer, or an await that resumes after the unload) answers `ModUnloaded` at once (since 1.0) and changes nothing:
no zone or class is set or removed, neither for the gone mod nor as Kiln's own, and Kiln logs it once per mod and member.
A call from the mod's `OnUnload` is still the mod's and acts as before. So does one from code that Kiln itself still runs
while it takes the mod down (the rest of a Kiln task it canceled, a `finally`): a zone or class removed there is removed
from the world too. Once a reload of the mod runs, its zones and classes are the new load's, and the old one is answered
`ModUnloaded`.

## The zone

| `RuleZone` | What |
|---|---|
| `Name` | the zone's name for players and events (empty: the key) |
| `Rules` | `ZoneRules` flags; `None` is a zone that only decides its area (inside a bigger zone it lifts that zone's rules) |
| `Shape`, `Center`, `Radius`, `Min`, `Max` | a box (`Min`..`Max`, corners in any order), a sphere (`Center`, `Radius`) or an upright cylinder (`Center`, `Radius`, `Min.Y`..`Max.Y`) |
| `Altar` | a Flame Altar of `Build.Bases`: the zone is its base's build area, followed as the base grows (about every two seconds), held while the altar is gone, and found again after a restart by the base's centre (within 1 m) |
| `Exempt` | `RuleExemptions`: `Groups` (Kiln.Permissions groups: the player's own, their server user group's, inherited), `SteamIds`, `Permission` (a node), `Admins` (Kiln.Permissions' admins) |
| `VisitorKinds` | which hosts "visitors only" covers for interaction kinds (default all; `InteractionKinds.Container` keeps chests shut to taking and leaves stations open); needs `gameplay.kinds` |
| `RespawnFallback` | "no respawn": where a player goes who has no earlier allowed respawn point (null: the respawn stands, and the event says so) |
| `Persistent` | kept with the world (default); false: until the server stops |

## How each rule is enforced

Each rule uses the mechanism that already covers it, so nothing is duplicated:

| Rule | Mechanism | Rows it needs (besides `rules.zones`) |
|---|---|---|
| `NoBuilding` | a kiln.gameplay zone denying `Build` and `Break`: the game's own building code asks it on the server | `gameplay.build_hooks` |
| `NoTerraforming` | the same zone denying `Terraform` | `gameplay.terraform_hooks` |
| `VisitorsOnly` | the same zone denying `Loot`, `Transfer`, `Craft`, `Altar` and `Break` (not `Interact`), limited to `VisitorKinds` | `gameplay.intercept`, `gameplay.transfer`, `gameplay.altar_actions`, `gameplay.build_hooks` |
| `NoGlider` | `PlayerRules.NoGlider` for each player inside who is not exempt (a rule set per player, Kiln's own) | `kiln.rules`, `rules.no_glider` |
| `NoRespawn` | the respawn's teleport moved (below) | `kiln.combat`, `kiln.world` |

Every rule zone is one kiln.gameplay zone with `ZoneOverlap.SmallestWins` ([gameplay.md](gameplay.md#overlapping-zones-zoneoverlap-since-020-dev3216)),
registered as Kiln (no mod's unload removes it; the zone goes when its mod is not loaded, and comes back when it is).
Its allowed players are the exempt ones online (refreshed about once a second, and when a player joins or leaves or
permissions.json changes) plus `Exempt.SteamIds`; kiln.gameplay's own admin pass is off (`AllowAdmins`): `Exempt.Admins`
asks Kiln.Permissions, whose admins are its admin groups and, when permissions.json says so, players with the server's
kick/ban right. A player who has just joined is treated as not exempt until the next refresh (under a second).

A rule whose hooks are still being installed (kiln.gameplay installs the building and terraforming hooks on demand, at a
safe moment) is set and holds once they are in: meanwhile the zone is registered without those denies, `Enforced` leaves
the rule out and `Reason` says what it waits for. A rule whose row is off is refused by `Set` (`RuleUnavailable`).

## Overlaps

The smallest active zone that holds a position decides there, with its own rules and exemptions; of two the same size,
the newer one (`Order`: a replaced zone keeps its place). A zone with no rule inside a bigger one lifts the bigger one's
rules inside it. Kiln.Rules decides the glider and respawns with the same order kiln.gameplay uses for the rest (the
volumes are computed alike), so a position is decided by one zone for every rule. Plain `Gameplay.Protect` zones
(`ZoneOverlap.Combine`, every mod's claims) still deny wherever they hold, inside rule zones too; another mod's
`SmallestWins` zones take part in kiln.gameplay's decision but not in `RuleZones.At`. A tool hit made larger by
`PlayerRules.DigRadius` and the other radii ([rules.md](rules.md)) is checked over its whole sphere with the same order:
it keeps its size only when the whole sphere lies inside a zone that allows terraforming there and ranks before every
zone that denies it; otherwise it runs at the game's size.

## Respawns

"No respawn here" moves a respawn that would land inside the zone, for players who are not exempt: to the player's last
respawn point no zone refused (`LastAllowedRespawn`, recorded at every respawn Kiln did not move once the world has a
"no respawn" zone, kept with the world by SteamID), unless that point is refused now too; else to the zone's `RespawnFallback`; else the respawn stands and
`RuleZoneRefusedEvent.MovedTo` is null. Kiln moves the respawn's own teleport (`TeleportEvent` while the player is dead,
after every other handler): no second loading screen. When a player is alive again away from where they fell and no such
teleport was seen, Kiln teleports them (`Teleport.To`) instead. A player revived where they fell (within 6 m) is not
respawning. That the game's respawn shows as a `TeleportEvent` is not yet confirmed in a running game (the gameplay
client checklist, item 7); the second path covers it either way.

## Refusals

`RuleZoneRefusedEvent` follows kiln.gameplay's refusals of a rule zone's denies: `BuildEvent` with
`Outcome = DeniedByZone` (building, dismantling, terraforming), and `LootEvent`, `CraftEvent`, `ContainerTransferEvent`,
`ContainerActionEvent` or `AltarActionEvent` still canceled after every handler and naming the zone; one per player,
zone and step. A respawn Kiln moved is one too. The glider gives none: the game asks every step whether it may open, with
no attempt to report; `PlayerRuleZoneChangedEvent` says when a player enters a zone where it is shut. Kiln subscribes to
these events only once a zone needs them (a world without rule zones subscribes to nothing); the building events are
what installs kiln.gameplay's building hooks, so a world with a "no terraforming" zone gets them too.

## Kept with the world

The zones (each mod's, persistent ones) and the players' last allowed respawn points are Kiln.Rules' own world data
(Kiln.Saves `WorldData`, owner `kiln-rules`, key `rule-zones`), saved with every world save. A zone of a mod that is not
loaded stays in the book, inactive. Zones a hosted world's mods set before the game loads the world (their `OnLoad`)
stay and count as newer than the saved ones; a saved zone under the same key is replaced by the new one. The saved zones
are taken up at the first `RuleZones` call, or as soon as kiln.saves runs for any other reason.

## With other mods and players without Kiln

All rules are the server's: a game without Kiln joined to the server is refused building, terraforming and taking as the
server's building code and kiln.gameplay refuse them, and its glider is closed by the server's answer (one without
Kiln's glider hook predicts it opening and is corrected). **What a joined game shows while it is refused (a ghost
placement, a glider that opens and closes, a container window) is not yet tried with a real joined client.**

Loot chests (Kiln.Blocks' `LootChests`, also new in 0.2.0-dev.32.16): a chest's lock is an object protection, checked
before zones, so a locked chest refuses the press itself; a paid-open loot chest inside a "visitors only" zone still
refuses taking (the zone's `Loot`/`Transfer` deny); a mod that wants such chests open sets `VisitorKinds` without
`InteractionKinds.Container`, or a smaller zone around them.

## Altar classes

| Member | What |
|---|---|
| `AltarClasses.Available` | capability `rules.altar_classes`: a server world runs and `kiln.gameplay`, `kiln.build`, `kiln.saves` are on. When on, it starts kiln.saves, which hands back the classes kept with the altars: a mod that gates altars asks it in `OnLoad`, so its gates hold again after a restart |
| `AltarClasses.Set(altar, class)` | marks a Flame Altar of `Build.Bases` (replacing its class, whoever set it). Ok, `NotAnAltar`, `PartUnavailable` (`Uncounted` or `Hidden` asked where its row is off: the reason names the row; or `Uncounted` past the room under the game's 16 base structures: the reason says so; nothing changed), `ModUnloaded` (a call of a mod that already unloaded, above) |
| `AltarClasses.Remove(altar)`, `Get(altar)`, `All` | `NotFound` / null when it has none; `Remove` answers `ModUnloaded` (above) |
| `AltarClass` | `Name`, `NoTeleport` (players not exempt cannot fast travel to it), `Uncounted` (it does not count toward the base limit), `Hidden` (other players' games are not sent it), `Exempt` (as a zone's; the host always) |
| `AltarClassInfo` | `Altar`, `Owner`, `DisplayName` (the name, else "altar" and the entity), `Class`, `Active` (its mod is loaded), `Kept` (kept with the altar for a restart) |
| `AltarTeleportRefusedEvent` | a fast travel was refused: `Player`, `Altar`, `From` |
| `AltarClasses.UncountedAvailable`, `HiddenAvailable` | capabilities `rules.altar_classes.uncounted` and `.hidden` (since 0.2.0-dev.32.16, below) |
| `AltarClasses.Room()` | how many more altars may be marked `Uncounted` now (since 0.2.0-dev.32.16): an `AltarRoom` with `Room` (more allowed), `Total` (16 - the altar limit), `Used` (marked, mod loaded), `LeftOut` (taken off the game's count in the last step), `Limit`, `Hard` and a plain `Reason` when none may. It never throws: where Uncounted is off, off the tick thread or on a joined game `Available` is false and `Reason` says why |

A class is kept with its altar in kiln.saves' entity data (strict identity: the altar is matched by its template and
place after a restart, never to a look-alike); `Kept` is false for an altar kiln.saves cannot keep. The teleport gate
cancels the game's teleport on the server when a living player who is not exempt travels to the altar
(`TeleportEvent.TargetEntity`), after every other handler: every player's game obeys, with Kiln or without. A dead
player's respawn at the altar stands. **That a fast travel names the altar itself as its target entity, and that a
canceled fast travel leaves a joined game's loading screen cleanly, are not yet tried in a running game.**

A class goes with its altar. Entity ids are reused, so a class must not pass to the next entity that gets its
altar's id: about once a second Kiln.Rules drops any class whose id no longer names a Flame Altar of `Build.Bases`, and
a kept class also once kiln.saves no longer finds its altar (kiln.saves checks a kept altar's template and spawn every
second, so a destroyed altar and a new Flame Altar with its id are told apart). The game raises no event when it
destroys an altar, so for up to about a second after an altar is destroyed its class can still apply to the entity that
gets its id (up to about two seconds when that is a new Flame Altar and the class is kept); a session-only class (no
saved identity) can pass to a new Flame Altar with that id. kiln.saves' own data is left to kiln.saves.

**Uncounted** (`rules.altar_classes.uncounted`). The base limit is the game's own altar count: in every server step the
game zeroes ServerProgressSystem's count (program `home_base_count_reset`) and adds one per altar that is not abandoned
(`home_base_count`); nothing of it is saved, so a world's load counts again like any step. The checks that refuse a new
altar (the build cursor, the placement, a reclaim) compare that count with the altar limit at the world's Flame level,
and `network_server_progress` sends it to every player's game, whose build cursor compares it again. kiln.rules.base_count
(kiln-rules.dll; sigdb feature `rules.base_count`, all 7 builds) runs a stage right after `home_base_count` that takes
each named altar back off the count. The game has 16 base structures (the bases system's 16 reservation slots, the base
grouping's 16 areas; more than 16 bases break the game, docs/re/build.md sections 11 and 12), so at most
16 - the altar limit altars are left out in a step: the placement check adds pending reservations to the count, and with
at most that many left out the world's altars and pending placements stay within 16. `Set` refuses an `Uncounted` class
past that room (the reason gives the limit and the room); at an altar limit of 16 (Flame level 11 and above in the game's
table, or a mod's higher limit) there is none. When the Flame level rises later and the room shrinks, the altars past it
count again at once: a stage right after the game's `server_progress` (the program that writes the level) and a look at
every tick's Pre and Post (a mod's altar limit) put them back on the count before any check can use the old room; the
first ones the game counts stay left out. Nothing is left out while that stage is not in place. A step whose count was not reset first is left alone. Classes
of a mod that is not loaded count as before. Players' games read the server's count, so the limit holds the same for
players with Kiln or without; **what a joined game's build cursor and base list show with an uncounted altar is not yet
seen in a running game.** Native plugins: `kiln.rules.base_count` v1 (`kiln_base_count.h`: `set` the whole list of altars
to leave out, `state` what works and what the last step did); evidence in docs/re/build.md section 14.

**Hidden** (`rules.altar_classes.hidden`). Kiln.Rules holds the altar with `NetEntityHolds` (docs/kiln/services/network.md,
"Entity holds"): the server does not send it, nor its child entities (its no-build zone), to any player's game except
the host's and those of the online players the class exempts (by SteamID, group,
permission or as an admin; checked about once a second, so an exempt player who joins sees it within a second). The
altar's map marker is on its level model, which each game spawns itself from the altar it got, so a game that never
gets the altar has no marker for it. The base zones the game sends carry bounds only, so that game still has the base's
zone (docs/re/network.md "Entity holds"). A game that has the altar already when it is hidden
keeps its copy until the altar leaves that player's range or the player joins again: hide an altar before players come
near, or ask them to join again. Classes of a mod that is not loaded are sent as before. **What a joined game without Kiln
shows for a base whose altar it never got (map, base list, building inside the zone) is not yet seen in a running game.**

## Capability rows

| Row | Kind | Reported by | What it says |
|---|---|---|---|
| `rules.zones` | managed | Kiln.Rules, at its first service tick and about once a second | rule zones work: a server world runs and `kiln.gameplay`, `gameplay.zone_overlap`, `kiln.players` and `kiln.saves` are on; `pending`/`session` before a server world runs, `wrong-side` on a game joined to a server, the input's reason when one is off. Each rule's own rows are checked at `Set` and in `Enforced` (table above) |
| `rules.altar_classes` | managed | Kiln.Rules, as above | altar classes and their teleport gate work: a server world runs and `kiln.gameplay`, `kiln.build`, `kiln.saves` are on |
| `rules.altar_classes.uncounted` | managed | Kiln.Rules, as above | `Uncounted` works: `rules.altar_classes` and `rules.base_count` are on and kiln.rules.base_count works here (`service-older` without its table, `symbol-missing` when its checks failed, `faulted` when kiln.world stopped its stage); as `rules.altar_classes` when that is off |
| `rules.altar_classes.hidden` | managed | Kiln.Rules, as above | `Hidden` works: `rules.altar_classes` and `net.entity_hold` are on; as `rules.altar_classes` when that is off |
| `rules.base_count` | sigdb feature | kiln.rules | the game's altar count, its reset, the three limit checks and the reservation getter resolve on this build (all 7 so far); lowered when kiln.rules.base_count is missing or its checks failed |
| `gameplay.zone_overlap` | managed, static | Kiln.Gameplay, at its start | kiln.gameplay's zones resolve `ZoneOverlap.SmallestWins` (`service-older` with an older kiln-gameplay.dll) |
