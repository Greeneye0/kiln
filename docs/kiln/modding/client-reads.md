# Client reads: what a mod can know on a joined client

Since 1.0, game client only. Everything here works hosting or joined, and needs neither Kiln nor your mod on the server.
Kiln looks at nothing until a mod asks.

When this client does not know something, the read says **unknown**. Never take unknown for "no": a dedicated server, a
Kiln before 1.0, a game build Kiln has not measured and the first moment in a world all answer unknown.

> **Not checked in a real game yet.** These reads are covered by host tests and by checks of the game's code. Tell us what
> you see.

## What the player is doing

`Client.Activity` gives one answer: playing, typing, in a menu, on the map, dead, loading or in the main menu, and whether
the world round the player has finished loading. A mod that opens something on a key asks for `Playing` and nothing else.

```csharp
var now = Client.Activity;
if (now.Kind == ClientActivityKind.Playing && now.AreaLoaded == true)
    ShowMyHud();
else if (now.Kind != ClientActivityKind.Unknown)
    HideMyHud();
```

| `Kind` | When |
|---|---|
| `MainMenu` | the main menu, the screen before it, the credits, also while the player types there |
| `Loading` | a loading screen, the story film, or the world round the player still loading |
| `Playing` | in the world with the game's HUD (also with the interface hidden): the keys move the character |
| `Typing` | in the world, and a text field of the game or of Kiln has the keyboard |
| `Menu` | a window is open: inventory, chest, pause menu, settings, or one of Kiln's |
| `Map` | the world map, as its own screen or as the tabbed menu's map tab |
| `Dead` | the character is dead and not back yet |
| `Unknown` | Kiln cannot tell |

`AreaLoaded` is the game's own "ready for gameplay" mark round the player: true, false, or null when Kiln cannot tell.

On a game build where Kiln has measured the screens and not the rest (the capability `ui.activity_game` is off), a text
field of the game is not seen, so the map answers `Unknown`; the tabbed menu's map tab answers `Menu`; and `AreaLoaded` is
null. **`Playing` is then also the answer while the player types in the game's chat.** A mod that acts on a letter key asks
`Capabilities.Is("ui.activity_game")` too.

## The base the player stands in

`ClientBases` is the client's own copy of the base list: every base it knows, its box, the containers its flame altar
lists for crafting from storage, and which one the player stands in. A server mod has `Bases`.

```csharp
var where = ClientBases.Standing(out var home);
if (where == ClientBaseState.Outside)
    HideStorage();
else if (where == ClientBaseState.Inside && Capabilities.Is(ClientItems.ReadCapability))
    foreach (var chest in home!.CraftingStorage)
        Show(chest, ClientItems.Read(chest), ClientItems.ContainerName(chest));
```

`Standing` answers `Unknown` until the player is in a world (and for the first frame after the first call of the game);
`TryGetAll` answers false then. Both read the game's memory when called, on the game's main thread (`Client.Tick`,
`Client.Post`). `CraftingStorage` is what the altar lists: the Magic storage chests and the refilling trees and bushes
players planted. A small flame altar lists none, and ordinary chests are never listed: find those with
`ClientItems.FindInventories` and `ClientBase.InBox`. A chest the server has not sent this client reads as null: unknown,
not empty.

## Graves and flame altars

`ClientPlaces` reads the places the game's map keeps for this player: where their graves are, and the flame altars, with
the preferred spawn altar marked and the name a player gave an altar.

```csharp
if (ClientPlaces.TryGetGraves(out var graves))
    foreach (var grave in graves)
        PointAt("Your grave", grave);
if (ClientPlaces.TryGetAltars(out var altars))
    foreach (var altar in altars)
        PointAt(altar.IsPreferredSpawn ? "Home: " + altar.DisplayName : altar.DisplayName, altar.Position);
```

False means this client cannot tell (no character in a world, a dedicated server, a game build Kiln has not measured); an
empty list means there is none. Both read the game's memory when called, on the game's main thread. An altar's `Name` is
null when nobody named it, and also while the altar is not loaded on this client; `DisplayName` always has something to
show. Who placed an altar is not known on a joined client. The game's other map markers (points of interest, quests,
players' pins) are `MapGameMarkers` of `Kiln.Map`.

Since 1.0, call `ClientPlaces.OpenAltarRename(altar.Entity)` on the client main thread, from the map or elsewhere.
True requests the game's rename window. The player edits the name and the game handles confirmation, the usual
length limit and saving. The player needs permission to rename the altar. Only one window can be requested at
a time. `ClientPlaces.RenamingAltar` gives its entity or `EntityId.None` and `TryGetAltars` reads the name back.
An unavailable name opens as an empty field. The window still needs a check in a running game.

`ClientPlaces.TryGetTrackedQuest` answers the quest the player has set as tracked in the journal, the one the game's map
follows, as the number the game keeps for it (0: none is tracked). `Journal.Find` of `Kiln.Quests` names it when the
number is a journal quest's entry id; that has not been seen in a running game yet. What the player has found and which
quests are done is `LocalJournal`, the explored map `MapFog`, the recipes `LocalJournal` with `Content.Recipes`.

Whether a chest of the world has been looted is `ClientPlaces.IsChestLooted`:

```csharp
if (ClientPlaces.IsChestLooted(chest) == false)
    PointAt("Not looted yet", at);
```

It answers null, not false, when this client cannot tell: a chest that is not loaded here (the server has not sent it),
an entity that is not a loot chest of the world, or a game build on which the entities cannot be read. Ask on the game's
main thread (`Client.Tick`, `Client.Post`); a tick or a Kiln task works too.

## The game's own keys, buttons and volumes

`GameUserSettings` (in `Kiln.Ui`) reads what the player set in the game's options: which keys and controller buttons an
action has, named as `GameInput` names actions, and the volumes of the sound options.

```csharp
if (GameUserSettings.TryGetBinding(GameAction.Interact, out var use))
    ShowHint("Open: " + use.DisplayName);
if (GameUserSettings.TryGetVolumes(out var volume))
    SetMyVolume(volume.Master * volume.Game);
var watching = GameUserSettings.OnChanged(RedrawHints);
```

Kiln reads the game's settings file (in Steam's `userdata` folder, of the account Steam says is signed in) and nothing
else there, never on the game's thread, and never writes it: the first call starts the read and answers false, and later
calls look again after two seconds. On Linux and the Steam Deck the game's side of Proton does not name the account, so
there the file saved last counts. The file is what counts, not the options page: a change shows once the game has saved
it. `OnChanged` calls you when a binding or a volume changes while the player is in a world; dispose it to stop.

What the answer cannot say is null, not "none". The game saves only what the player changed, and Kiln knows the game's
default for Interact, Jump, Glide, Block and the two attacks: for another action nobody changed, `Keys` is null, and also
for one the player put on something that is no key, such as the mouse wheel. On a controller the game's two presets are not
in the file, so beyond Interact `Pad` is known only for buttons the player set in their own scheme. `SecondaryAttack` is
the aim: with keyboard and mouse the game aims with its Block key, so the two have the same `Keys`.

## A character's voice and look

The voice a character speaks with is part of its look, which the game sends to every player. `Appearance.ClientOf` reads
it, for the local player or any other the game draws:

```csharp
if (Appearance.ClientOf(Client.LocalPlayer) is { Voice: { IsNone: false } voice })
    PickLines(voice.DisplayName);
```

Null means this game cannot tell. It is the game's own look, without what Kiln's look layer adds. Ask on the game's main
thread, a tick or in a Kiln task. `Appearance` is experimental: a mod that uses it opts in once in its project file, with
[KILNX037](analyzers.md#kilnx037).

## The player and the others

Shroud time and what a player is doing are read with the members a server uses, which answer on a joined client too:

```csharp
var me = PlayerStates.Read(Client.LocalPlayer);
if (me?.ShroudTimeLeft is { } left)
    ShowShroud(left, me.ShroudResistanceMax); // the full time, in seconds
if (Client.TryGetOtherPlayers(out var others))
    foreach (var other in others)
        if (PlayerStates.Check(other.Entity, PlayerStateId.Gliding) == true)
            ShowGlider(other.DisplayName);
```

For a bow, staff or wand, use [the ranged hand](../services/players.md#the-ranged-hand).
`Client.GetRangedWeapon` and `Client.RangedWeaponChanged` include quick aim and an idle
weapon held from the bar. They work for your own player and loaded friends.

What an effect takes off the time is on the attribute sheet, `new Player { Entity = Client.LocalPlayer }.Attributes()`
(`ShroudTimeReduction`). Of another player a joined client has what the server sends to draw them: what they are doing,
not their numbers. The animation graph a character plays is `ActorAnimations.ScreenGraphOf`. The raw terrain round a
point and whether it is loaded are [`Queries.ReadCells` and `Queries.IsAreaLoaded`](../services/queries.md#the-cells-themselves-and-what-is-loaded-since-10).

## Main menu and Play Selection (since 1.0)

A client mod can put a button immediately above Play or a tile before the game's Start
and Join tiles. Lower `order` comes first, with ties in registration order. The row
shares the available width and keeps keyboard and controller focus in screen order.
Use a zero-based intro `slide` or pass a `picture` from `Ui.NativePanel.CreatePicture`.
Keep the picture alive while the tile uses it. The game image appears while it loads.
Dispose the returned entry to remove it. Kiln also removes it when the mod ends.

```csharp
_ = Client.Sessions.Ready; // begin watching the menu and successful destinations
void PlayAgain()
{
    if (Client.Sessions.Ready && Client.Sessions.LastWorld is { } world
        && Client.Sessions.LastCharacter is { } character)
        Client.Sessions.StartWorld(world, character, WorldMode.Hosted, Client.Sessions.LastAccess);
}
Ui.Menus.AddBeforePlay("Host again", PlayAgain);
Ui.Menus.AddPlayTile("Host again", "Use my last hosting choice", PlayAgain, order: 10, slide: 2);
```

Read `Client.Sessions.Worlds` and `Characters` to offer a choice. The first read asks the
game for its lists. Read again on a later menu frame. Pass each save's `Slot` unchanged,
including its local or cloud location. Start an existing world in `WorldMode.Offline`
or `WorldMode.Hosted`. A player who changes the selection can interrupt a pending start.

Since 1.0, `Client.Sessions.Access` reads the player's Session Mode, including `WorldAccess.Offline`.
Omit `access` to host with that setting, or with `WorldAccess.Friends` when Offline.
You can also pass `WorldAccess.Public`, `WorldAccess.Friends` or `WorldAccess.InviteOnly`.
The game still supports invitations alone even though its menu no longer shows that choice.
Hosting saves the new choice as the Session Mode screen does. Offline play leaves it alone.
If starting fails, Kiln restores the previous choice when the menu returns, unless the player
has changed it. For `AccessUnavailable`, choose Friends or Public in Session Mode and try again.
On a build where Kiln cannot read access, omitting it leaves the choice to the game.

`LastAccess` is the choice used the last time hosting succeeded, even after playing offline.
Both reads return null until known. Older history has no access value. The example can reopen
a public world, so label that choice clearly for the player. This runs on the host's client
and changes no network messages. Other players and dedicated servers need no update.

Call `Client.Sessions.Join(address, password)` inside a button, tile or `Ui.Menus.OnPlayMenu`
callback. Elsewhere it returns `WrongThread`. Supply an IPv4 address with port or use
`LastServer`. Pass the password as a span and clear your own input afterwards. Kiln
passes it directly to the game's queue. The local history in `state/menu-sessions.txt`
contains only successful destinations observed while the service was active, including
the server address, world and character slots, mode and last hosted access. Treat addresses as private.

Both actions return `InWorld` while playing, and `Busy` if another request is underway.
After `Pending`, poll `Client.Sessions.Result` for your own outcome. For `GameError`,
`Client.Sessions.GameError` gives the game's error kind. The game shows its usual
translated explanation. `Cancel()` stops your pending selection or retracts a join
in the same callback. Once the game takes the request it returns `TooLate`.

This uses the game's normal menu commands and leaves version, mod and backup checks
in place. A server needs no matching mod or update. An older or unsupported client
returns empty lists, null entries or `Unavailable`. Layout, controller focus and the
full loading flow still need a live client check.
