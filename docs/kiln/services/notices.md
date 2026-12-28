# Notices: short messages on a player's screen from the server (since 0.2.0-dev.31.33)

Mod API 0.2.30, `Notices` in Kiln.Blocks (namespace `Kiln`). A server mod shows a line on one player's screen (or on
everyone's) as Kiln's toast, the corner message Kiln's overlay draws. It is the one thing a solo player sees for sure:
`Chat.Tell` goes to the chat window, which a solo world does not show. Asked for by Living Legends.

| Layer | Where |
|---|---|
| Managed | `managed/services/Kiln.Blocks/Notices/Notices.cs` (`Notices`, `NoticeResult`, `NoticeDelivery`, the channel); `Notices/NoticeHud.cs` (the game's HUD on this game's screen) |
| Native | kiln-core's `kiln.ui.hudline` v1 (`native/core/abi/services/kiln_ui_hudline.h`, `native/core/src/services/ui_native_hudline.cpp`, rules in `ui_hudline_core.h`; since 0.2.0-dev.31.35): `GameLine` and `Banner` |
| Channel | `kiln:notice` v1, optional: a vanilla or older peer is never sent a frame |
| Tests | `managed/tests/Kiln.Blocks.Tests/NoticesTests.cs`; `native/core/tests/ui_native_hudline_test.inc` (in `test-ui-values.sh`); `tools/sigport/tests/test_xp_line.py`; lab `mods/tests/ll-api-test` (no client: refusals only) |
| Capability | `ui.notices` (the server half); on a game client `ui.hud.lines` and `ui.hud.banner` (the game's HUD, sigdb features) |

```csharp
var r = Notices.Show(player, "Cade is waiting at the saw.", ToastKind.Info, seconds: 6);
if (!r.Ok) Log.Info(r.Reason);           // NotInGame, Throttled, NoNoticeClient, NotDelivered
Notices.ShowAll("The Shroud thickens tonight.", ToastKind.Warning);
bool draws = Notices.CanShow(player);    // the host's own player with Kiln's overlay, or a joined Kiln 0.2.0-dev.31.33+ game

// since 0.2.0-dev.31.34 (mod API 0.2.31): where on the screen
Notices.ShowAt(player, "Rooms ready in Fernshade.", NoticePlace.TopCenter, ToastKind.Success);
Notices.ShowAllAt("Raid on the north wall!", NoticePlace.TopLeft, ToastKind.Warning);

// since 0.2.0-dev.31.35 (mod API 0.2.32): in the game's own HUD
Notices.ShowAt(player, "Cade's trust\nRenown +5", NoticePlace.GameLine, seconds: 8);   // under the game's +XP line
Notices.ShowAllAt("The caravan has arrived", NoticePlace.Banner);                       // like LEVEL UP!
```

## Where on the screen (since 0.2.0-dev.31.34)

`Notices.ShowAt(player, text, place, kind, seconds, chatFallback)` and `ShowAllAt(text, place, ...)` take a
`NoticePlace` (Living Legends #33; names of their own: a method group of mod API 0.2.0-dev.26 takes no new overload): `BottomRight` (Kiln's toast corner, and what a notice given no place uses), `BottomLeft`,
`TopRight`, `TopLeft` or `TopCenter`. Each place stacks its own notices, the newest nearest its edge: a new one pushes the
older ones up at the bottom and down at the top. A joined player whose game has Kiln 0.2.0-dev.31.33 shows it in the bottom right corner (see the
wire below); chat has no place.

The corners and `TopCenter` are Kiln's toast, drawn in its overlay. Since 0.2.0-dev.31.35 the game's own HUD has two
places, below.

## In the game's own HUD (since 0.2.0-dev.31.35)

Living Legends #41 (Marshall asked for the spot where the game shows its +XP and reward lines). Two more places, drawn
by the game itself on the player's game (client RE: [docs/re/game-ui.md](../../re/game-ui.md) "The HUD's experience
line"):

- **`NoticePlace.GameLine`**: a line in the column of the game's `+XP` line (the HUD's window `LootLog`: skill points,
  the XP line, then the item pickups), under the game's own XP line when one shows, in the game's font, size and plate
  like that line's label ("Enemy slain"). Each `\n` starts a row (four at most); at most six rows show at once, later
  notices wait for room (eight wait at most). `seconds` count from the line's **first draw**, and only while the HUD
  draws it: the HUD's window is not built while a menu is open (an NPC's dialogue, the inventory, the map), so a line given
  during a dialogue waits and shows when the dialogue closes, and a menu opened while it is up pauses it.
- **`NoticePlace.Banner`**: a message in the game's centre messages, the ring its `LEVEL UP!` goes through: one line
  (`\n` becomes a space) in the game's celebration style, with the sound of its "door unlocked" message (the same entry
  type, 9), shown as long as the game shows such a message: `seconds` does not apply. The game's ring holds 16; Kiln hands
  its banners over one a frame while there is room (the game would drop one pushed into a full ring) and keeps up to eight
  waiting. A banner waits while a menu is open, like a line. While any centre message shows, the game holds its item
  pickup rows (as it does for its own banners), so a run of banners holds them that much longer.
  Since 0.2.0-dev.32.16 the centre entry's layout (where its new flag, its two texts and its sound sit, and its size) comes
  from the build: sigdb reads each field's offset from the game's own centre-message drawer (`@ui/CenterDraw*`), so a
  build that moves them moves Kiln's entry with it, and one whose drawer is not found keeps `ui.hud.banner` off (lines
  stay on).

The game draws both in its own style: `kind`'s colour does not apply. Where the player's game cannot draw them, the
notice is Kiln's toast at `TopCenter`:

| The player's game | `GameLine` / `Banner` |
|---|---|
| Kiln 0.2.0-dev.31.35+, the client build Kiln's hooks know (client 26430625), rows `ui.hud.lines` / `ui.hud.banner` available | the game's HUD |
| the same, but the hook was refused, the client build is another one, or a draw faulted (the row says why, kiln.log once) | Kiln's toast, `TopCenter` |
| Kiln 0.2.0-dev.31.34 | `TopCenter` (the server sends that place: see the wire) |
| Kiln 0.2.0-dev.31.33 | the bottom right corner, as every notice |
| no Kiln | chat when `chatFallback`, else nothing (as every notice) |

**How, on the game client.** kiln-core hooks LootLogWindow's two calls of the game's XP line, both 5-byte `call`s (no
function entry is touched, so another loader's hooks on those functions keep working): at the update call (`0xc240f1`)
Kiln makes the call itself and answers the game's own answer *or* "Kiln has a line on screen" (a yes opens the column);
at the draw call (`0xc2442f`) Kiln calls the game's line only when the game said yes (else it would read `XP +0`), then
draws its rows as the game draws its label: a child frame, `NativeTextLine` with the label's style, the small font
size, the label's margins and plate, `NativeTextDraw`, the frame's end. Kiln owns its line record and never writes the
game's XP line state; it keeps its own copy of each text while a line or banner uses it and a moment after (the game
keeps the pointer, not the bytes: a banner's until the game has popped it from its ring), at most 256 texts, so a mod
that posts a new text every second (a timer) fills nothing; lines and banners are handed to the game's UI thread. Banners are pushed from the update call,
inside the game's UI frame, with `CenterMessagePush` (`0xd92b30`). The hooks go in when Kiln.Blocks starts on a game
client (the first service tick), not at boot.

## Where a notice goes

| The player | What happens | `Delivery` |
|---|---|---|
| The host's own (a solo world, or the host of a co-op world) with Kiln's overlay | drawn at once, in this process | `Shown` |
| Joined, with Kiln 0.2.0-dev.31.33 or later | one `kiln:notice` message; their Kiln draws it when it arrives | `Sent` |
| Joined without Kiln, with an older Kiln, or a host without Kiln's overlay | chat (`Chat.Tell`, one line) when `chatFallback` is true (the default) | `Chat` |
| the same, with `chatFallback: false` | nothing (`NoNoticeClient`) | `None` |
| not in the world | nothing (`NotInGame`) | `None` |

So: a dedicated server reaches every player with Kiln and, through chat, every other one; a co-op world reaches its
host and its joined players the same way; a solo world reaches its one player on screen.

## Rules
- Text: 1 to 512 UTF-8 bytes; `\n` breaks a line (at most 4 lines); other control characters are dropped. Kiln's
  toasts do not wrap, so keep a line short. `seconds`: 1 to 30. `kind`: `ToastKind` (Info, Success, Warning, Error).
- At most 4 notices to one player in 5 s: more answer `Throttled` and show nothing. A refused one does not count.
- A 1.0 client draws at most 6 ordinary notices in 10 s. It reserves one more place in that time for Kiln's
  [warning that world saving stopped](saves.md#when-world-saving-stops). The rest are counted in kiln.log.
- A notice opens nothing and asks nothing. Windows of the server's own, with fields and buttons, are `ServerUi`
  (`kiln:server-ui`); `ServerUi.Hint` is that window's own toast. The two do not share a name or a channel.
- Server side, tick thread (`[ServerOnly]`, `[TickThreadOnly]`). No server world runs here (a joined client, the
  menu): `KilnUnavailableException` naming `ui.notices`. Without kiln.net the calls still run: the host's own player
  sees the toast, everyone else gets chat (or nothing). A bad text or time: `ArgumentException` / `ArgumentOutOfRangeException`. What
  the world decides comes back as `NoticeResult` (`IKilnResult`): `Ok`, `Delivery`, `Reason`.

## The wire
`kiln:notice` v1, message 1 `Notice` (server to client): `string text` (UTF-8, at most 512 bytes), `u8 kind`
(`ToastKind`), `u16` tenths of a second, then since 0.2.0-dev.31.34 `u8 place` (`NoticePlace`). The channel stays
version 1 so that older players keep their notices: a 0.2.0-dev.31.33 client reads the first three fields and leaves
the byte (Kiln's readers ignore what follows a message's fields), so it draws in its corner; a frame from a
0.2.0-dev.31.33 server has no place, which reads as `BottomRight`, and so does a place value this Kiln does not know.
Nothing names a player: the server sends to the player's own connection.

Since 1.0, only a warning that world saving stopped appends a byte with value 1 after the place. Older readers
ignore it and draw the warning under their ordinary limit. Other messages stay byte for byte the same.

`GameLine` (5) and `Banner` (6) came in 0.2.0-dev.31.35. A 0.2.0-dev.31.34 client reads a place it does not know as
`BottomRight`, so since 0.2.0-dev.31.35 a client says in kiln.net's handshake which places it knows: property
`kiln.notice.places`, the highest value as a number (`"6"`). The server sends a client without that property (or with a
lower value) `TopCenter` in their stead, the place a 0.2.0-dev.31.35 client uses itself where its game cannot draw them;
the other places go as they are. Nothing else on the wire changed.

A notice looks like Kiln's own toasts and names no sender: a server's mods can put any short text in the corner of a
joined player's screen (6 in 10 s at most), as they can say anything in chat. Players cannot turn notices off; Kiln's
server windows (`ServerUi`) have that setting.

## Quest XP at a dialogue line (since 0.2.0-dev.31.35)

Living Legends #42: XP a quest pays while the game's NPC dialogue is open (a talk objective that completes the quest, an
option's `do`, a Kiln topic) showed no +XP line, because the HUD's window is not built under the dialogue (a menu
screen: its gain's time runs out before the HUD draws again, and the line's state is made anew from the current values).
Kiln.Quests still pays the XP at once and once (the total does not change; deferring it to the dialogue's end would rest
on knowing when the player's menu closes, which a server does not). For the player at the dialogue it adds a `GameLine`
notice, "Quest" and "XP +n" (8 s, the game's own time), with no chat fallback. Their Kiln 0.2.0-dev.31.35 client draws it
when the dialogue closes; a 0.2.0-dev.31.34 one shows it at the top of the screen. A farewell or a line's stop is not
"under the dialogue": the game's own line shows for what they pay.

## Not seen in a real game
Every path but the lab's refusals: the host's own toast in a solo and a co-op world, a joined Kiln player's toast, the
chat fallback for a vanilla player. The places (0.2.0-dev.31.34) are drawn by Kiln's overlay code, not seen on a screen:
that the top stacks clear the game's compass and quest lines is a guess. `GameLine` and `Banner` (0.2.0-dev.31.35) rest on
static analysis of client 26430625 and the owner's live confirmation of the six XP line sites with a debugger (the
calls, the thread, the 8 s display time); Kiln drawing into them has not been on a screen: the line's look and spacing,
the banner's look and sound, and the quest line after closing a dialogue are for a client check.
