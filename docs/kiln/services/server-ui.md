# Server windows (`Kiln.ServerUi`)

A server mod offers windows to the players of its server; each player's Kiln draws them in the **Kiln menu > Server**
section. The server builds every page for the one player who looks at it, checks every message that comes back, and opens
masked fields only in the mod's `Submit`. The client keeps nothing but what is on screen. C#: `ServerUi`, `ServerWindow`
and the `Server*` row records (`Kiln.Blocks`, `namespace Kiln`). Since Kiln 0.2.0-dev.31.33, mod API 0.2.30.
In the project file, `<KilnServices>` lists `Stations` (Kiln.Blocks' assembly without Blocks' side and clients
defaults) or `Blocks`; the analyzer counts the server window types under either (since Kiln 0.2.0-dev.31.34, KILN108).

Kilnwarden's in-game setup and account window is built on it (Kilnwarden 0.2.0).

## Offering a window

```csharp
using Kiln;

[Subscribe] void OnLoad(ModLoadEvent _)
{
    if (!ServerUi.Available) return;   // no kiln.net here: nothing reaches a player
    _window = ServerUi.Register(new ServerWindow
    {
        Id = "setup",
        Title = "My mod",
        Visible = v => Permissions.Has(v.Player, "mymod.admin"),
        Page = v => new ServerPage([
            new ServerTextRow { Id = "intro", Text = $"Hello {v.Name}." },
            new ServerFieldRow { Id = "name", Label = "Name", MaxBytes = 40 },
            new ServerFieldRow { Id = "pin", Label = "PIN", Kind = ServerFieldKind.Secret, MaxBytes = 32 },
            new ServerButtonRow { Id = "save", Label = "Save", Sends = ["name", "pin"] },
        ]),
        Submit = async s =>
        {
            using var pin = s.Secret("pin");          // opened only here; dispose as soon as it is used
            if (pin is null) return ServerUiReply.Refuse("Type a PIN.");
            var bytes = ArrayPool<byte>.Shared.Rent(pin.ByteLength);
            try { pin.CopyUtf8To(bytes); /* use bytes[..pin.ByteLength] */ }
            finally { CryptographicOperations.ZeroMemory(bytes); ArrayPool<byte>.Shared.Return(bytes); }
            return ServerUiReply.Done($"Saved for {s.Viewer.Name}.");
        },
    });
}
```

- `Register` (tick thread) offers the window until the handle is disposed or the mod unloads; open copies then close with
  a notice. An id is `[a-z][a-z0-9-]{0,63}`, unique within the mod; a title is 1 to 64 characters.
- `Visible(viewer)` runs on the server before every list, page and submit: a player it refuses sees no entry, gets no
  page, and a submit from them is refused before `Submit` is called. It is asked again right before `Submit` runs, so a
  right taken away between the page and the press is honoured.
- `Page(viewer)` builds the page: when the player opens the window, after each submit (unless the reply carries a page),
  on `ServerUi.Refresh(windowId, player?)`, and every `RefreshEvery` (1 to 60 s) while it is open.
- `Submit(submit)` runs on the tick thread; the task may continue elsewhere. `submit.Text(row)` gives a Text, Number or
  Choice value ("" when empty), `Toggle(row)` a switch, `Secret(row)` an opened secret (null when empty or not sent).
  Kiln disposes every secret when the task completes, used or not. The reply's message is shown as the page's notice.
- `ServerUi.CanShow(player)`: the player's game draws server windows (Kiln 0.2.0-dev.31.33 or later, the channel up, the
  player did not turn them off). `ServerUi.Hint(player, windowId, text)` shows a toast "text (Kiln menu > Server)" on
  that game: it never opens a window, at most once a minute per window and player, and only to a player `Visible` lets in.
- `ServerUiViewer` is always the sender's own player, from the connection: entity, name, SteamID64 and account id from
  the server's records, and `Hosted` for a hosting game's own player. Nothing a client sends can choose it.

## Rows and limits

| Row | What the player sees | Limits |
|---|---|---|
| `ServerTextRow` | text, wrapped; `Style` Normal, Heading, Muted, Success, Warning, Error | 1 to 2048 characters |
| `ServerChecklistRow` | lines with a mark (done, working, waiting, failed), each with an optional detail | 1 to 16 lines |
| `ServerFieldRow` | a field: `Text`, `Number` (a whole number) or `Secret` (masked) | `MaxBytes` 2 to 1024 (default 128); a Secret has no `Value` (`ArgumentException`: a server never sends a secret back) |
| `ServerChoiceRow` | a drop-down | 1 to 64 options, values unique |
| `ServerToggleRow` | a switch | |
| `ServerButtonRow` | a button; `Danger` draws it red; `Confirm` asks first | `Sends` names at most 32 field, choice or toggle rows of the page |
| `ServerLinkRow` | the link with Open in browser and Copy; `Sensitive` shows only its host and "…" until Show | an absolute https URL (http only for 127.0.0.1, ::1, localhost), at most 2048 characters, no user info |
| `ServerTableRow` | a read-only table | 1 to 8 columns, up to 256 rows |

A page has at most 200 rows and is at most 32 KiB on the wire; ids are `[a-z][a-z0-9_-]{0,63}`, unique in the page. A page
that breaks a rule (or a `Page` that throws) is shown to the player as a short error, the server's log says why, and its
buttons do nothing until the page is right.

## On the player's game

**Kiln menu > Server** lists the windows the server this game is on offers to this player. A window opens only when the
player picks it there: a server can never pop one up (`Hint` is a toast). Since 1.0, client mod code can call
`Ui.OpenServerWindow(modId, windowId)` to open the **Server** page with an already-offered window chosen (the player
still presses Open, and the switches below still apply), and read `Ui.SelectedServerWindow` for what is currently chosen.
Kiln draws the rows with its own widgets:

- Every line wraps at the window's width (since 0.2.0-dev.32.20, kiln#185): text rows of every style, checklist lines and
  details, field labels over their fields and hint lines, table cells (at their column's width) and a link row's line (a
  long link breaks anywhere; the row's buttons go on the line under it). A heading too wide for its separator line (the
  line pads it on both sides) is its text, wrapped, over a plain line. Labels sit above fields and choices in both looks,
  and above switches in the classic menu. Long button labels wrap inside their buttons, which grow taller to fit; long
  confirmation answers stay in the rows when they do not fit in the dialog's foot. Checklist details align under their
  label, including wrapped lines.
- The player resizes the window by its right edge, bottom edge or bottom right corner (a press there that the window's
  own pop-ups, the link question or another window cover is theirs, not a resize; a click without a drag changes nothing).
  It opens 635 units wide and as tall as its rows; after a resize it opens at the size the player gave that window (kept
  in `ui-placement.json`, as Kiln's other windows keep theirs), never shorter than its head, title and buttons need. It
  always stays inside the screen.
- A page with a Secret field always shows Kiln's own line "Never type your Steam, Discord or game password here."
- A Secret field is masked (no copy or cut, no undo); what is typed lives in a pinned buffer of Kiln's, sealed when the
  button is pressed and cleared right after, when the window closes or another is picked, and when the section is not
  drawn for a frame. Kiln's overlay leaves no copy of it in Dear ImGui's own state ([ui.md](../ui.md#the-kiln-menu-the-mod-manager)).
- **Open in browser** goes through `Client.OpenUrl` ([client.md](../client.md#opening-a-link-clientopenurl-since-mod-api-0230)):
  Kiln asks first, showing the full host. **Copy** puts the link on the clipboard (its ASCII form, as `Client.OpenUrl`
  gives the browser). A Sensitive link's host is read from its scheme and authority alone when the page arrives; a
  Sensitive link that `Client.OpenUrl` would refuse is not shown at all.
- Closing the Kiln menu, or picking another section, closes the window (on the server too): nothing it showed stays.
- The switches at the top: **Server windows** (all servers; on by default) and **On this server**. Off means this game does
  not answer the server at all (`CanShow` is false there and it lists nothing); a window open when it is turned off closes.
  The setting is kept in `kiln/data/kiln-ui/server-windows.json`.

A game that hosts its world runs both halves: the host's own Kiln menu shows its own server's windows through the same code
(its player is a connection like any other, with its own nonce and keys and the same checks).

## The channel

`kiln:server-ui` v1, optional (a vanilla or older peer is never sent a frame), at most 32 KiB per message, JSON as
`kiln:ui-command`. Messages: `Hello` S→C {nonce (16 random bytes, per connection and player), serverKey (X25519 public key),
keyId (the first 8 bytes of its SHA-256)}; `HelloAck` C→S {nonce, clientKey (a fresh X25519 public key per connection),
off, v}; `List` S→C (the windows `Visible` lets this player see: id, mod, title; seq); `Open` / `Close` C→S {nonce,
window}; `Page` S→C {nonce, window, revision (u64, increasing), page}; `Submit` C→S {nonce, id (u64, strictly increasing
per nonce), window, revision, button, values, secrets}; `Reply` S→C {nonce, id, ok, message}; `Hint` S→C {nonce, window,
text}; `ListAck` C→S {nonce, seq} (message 9, since 0.2.0-dev.33.4); `ReplyAck` C→S {nonce, id} (message 10, since
0.2.0-dev.33.4). A window on the wire is `<mod id>/<window id>`.
Nothing names a player, an account or an admin flag.

The channel's version stays 1: kiln.net routes a channel only between peers that have it under the same version, so a
new version would cut every older peer off. The messages carry their own revision instead: a game says `v: 2` in its
`HelloAck` (Kiln 0.2.0-dev.33.4 or later; an older game says none, read as 0; 2 means it confirms lists and replies), a
`List` carries `seq` (decimal u64, new for each new list, the same when it is sent again), `ListAck` is message 9 and
`ReplyAck` is message 10. A `Reply` is unchanged on the wire. A field an older peer does not know is skipped when it
reads the message, and a message id it never registered is dropped by kiln.net unread.

A Hello the game has not answered is said again under the same nonce: 2 s after the first, doubling to every 30 s, until
a HelloAck comes (a game with server windows off never answers, so it keeps hearing it every 30 s). A Hello sent at the
join can be lost before the player's game takes it: 0.2.0-dev.31.33 to 31.35 sent it once, and such a player saw "No
server windows here" for the whole session. The game answers the same Hello again with the same answer (same key), for
the case where its answer was the one lost. `kiln:ui-command` says its Hello again the same way, until a request, cancel
or status under that nonce arrives. kiln.log on the server: "the game of <entity> did not answer its hello in 2 s: said
again" once per connection, and "the game of <entity> answered its hello: server windows on/off there" when it does (the
first 100 such lines: they have a budget of their own, apart from the lines that say why a message was refused). The same
nonce with another server key is not that Hello: the game changes nothing and does not answer it.

### The window list arrives (kiln#284)

`SendTo` returning true means queued, not delivered ([network.md](../network.md)): a frame the game will not take for
2 s is dropped and nobody is told. Before 0.2.0-dev.33.4 the server counted a list as sent before sending it, and sent a
list only when it changed, so a join whose first list was lost (or could not be sent) showed an empty Server section
until the player turned Server windows off and on (sdfox945's report: 13 minutes, a dedicated server that dropped frames
during the join). Since 0.2.0-dev.33.4:

- The server records a list as sent only when the send went out. One that could not be sent goes at the next list check
  (every 2 s).
- A game that said `v: 2` confirms each `List` it takes with a `ListAck` of its `seq`. Until the latest list is confirmed
  the server says it again under the same `seq`: 2 s after it went out, doubling to every 30 s, as the Hello. A
  confirmed list goes again only when it changes, so a game that has its list hears nothing more.
- The game takes a list once per `seq`: the same list again is confirmed again (its confirmation was lost) and not taken
  twice, and an older list that arrives after a newer one is dropped. A list without a `seq` (an older server) is taken
  as before and confirmed with nothing. A list that arrives while the game is off means its "off" was lost: it says
  "off" again.
- A `HelloAck` (on) from a `v: 2` game means it holds no list (its first answer, or on again after off, also when its
  "off" never arrived): it gets the list now, under the same 2 a second as other opens.
- A page that could not be sent goes again as it was (its revision, notice and a reply's own page) 2 s later, after
  `Visible` is asked again, unless a newer page goes first.
- On the game, what was recorded before a send is undone when its link does not take it: a `HelloAck` is said again at
  the next tick, a window whose `Open` did not go out closes with "The server could not be reached: open the window
  again.", a submit that did not go out shows "Not sent: the server could not be reached. Try again." instead of waiting
  (its buttons work again), and a `Close` goes at the next tick unless the player opened that window again meanwhile.
- A window the player picked that has no page 2 s later (the server's page was lost on the way) sends the same `Open`
  again, 2 s after, doubling to every 30 s, until a page or a closed notice comes. Every server answers an `Open` of a
  window it has open with its page again (unchanged since 0.2.0-dev.31.33), so this works with an older server too.
- Not covered yet: a `Page` lost on the way after the window has its first one (a refresh, or the page a reply carries):
  the window keeps the page before it, and the next press is refused "The page changed: look at it again" and answered
  with the current page. Messages from the game to the server are not dropped this way: the game's outbox keeps them until
  the game takes them ([network.md](../network.md)).

| Game \ server | Server before 0.2.0-dev.33.4 | Server 0.2.0-dev.33.4 or later |
|---|---|---|
| **Game before 33.4** | As before: a lost or unsent list leaves the section empty until Server windows off and on. | A list that could not be sent goes at the next check (2 s). A list lost on the way: as before (the game confirms nothing, so it is not said again, and nothing floods it). |
| **Game 33.4 or later** | As before: the server's lists have no `seq` and the game confirms nothing (no `ListAck` is sent); a lost list needs off and on. The game's own fixes (a `HelloAck`, `Open`, submit or `Close` its link did not take, and a window that asks for its lost page again) work with any server. | A lost list goes again 2 s after it went out, then at 6, 14 and 30 s and every 30 s after, until the game confirms it; a list that could not be sent goes at the next check (2 s). |

kiln.log on the server, at most once per connection each and with a budget of their own (the first 100): "the window
list for <entity> could not be sent: sent again in 2 s", "the game of <entity> did not confirm its window list in 2 s:
sent again (until it does, at most every 30 s)" and "<mod>/<window>: a page for <entity> could not be sent: sent again
in 2 s". On the game, once per connection each: "server-ui: a <message> to the server could not be sent: undone, or said
again" and "server-ui: no page came for <mod>/<window> in 2 s: asked again (until one comes, at most every 30 s)".

### The reply to a submit arrives (kiln#284 review)

A window shows "Sending…", with its buttons off, from the press until the server's `Reply` to that submit. A `Reply` is
a frame like any other from the server: one the game would not take for 2 s was dropped, and the window stayed on
"Sending…" until the player closed it and opened it again. Since 0.2.0-dev.33.4, the same way as the list:

- A game that said `v: 2` confirms each `Reply` it takes with a `ReplyAck` of its submit `id`. Until it does, the server
  says the same `Reply` again: 2 s after it went out (or could not be sent), doubling to every 30 s, so the window leaves
  "Sending…" within a few seconds. A confirmed `Reply` is never said again.
- The game takes each `Reply` once: the same `Reply` again (the confirmation was lost) is confirmed again and changes
  nothing, so there is no second notice and a later submit that is still waiting keeps waiting. A `Reply` for a window
  that has closed is confirmed too, so the server stops saying it. The game sends `ReplyAck` only to a server whose lists
  carry a `seq` (0.2.0-dev.33.4 or later: the ones that know message 10).
- An older game confirms nothing, so the server sends it each `Reply` once, as before (never a resend it could not stop).
  An older server is never sent message 10 (it would drop it unread) and says each `Reply` once. A lost `Reply` in those mixes still leaves "Sending…"
  until the window is closed, as before; nothing floods either end.
- At most 32 unconfirmed `Reply`s wait per game; a game that never confirms loses the oldest first, so its entries do not
  grow. A game that turns server windows off, or leaves, loses them.

| Game \ server | Server before 0.2.0-dev.33.4 | Server 0.2.0-dev.33.4 or later |
|---|---|---|
| **Game before 33.4** | As before. | As before: the game says no `v`, so each `Reply` goes once and nothing waits for a confirmation. |
| **Game 33.4 or later** | As before: the server's lists have no `seq`, so no `ReplyAck` is sent. | A lost `Reply` goes again 2 s after it went out, then at 6, 14 and 30 s and every 30 s after, until the game confirms it. |

kiln.log on the server, once per connection and from the same budget of 100 as the list lines: "the game of <entity> did
not confirm a reply in 2 s: sent again (until it does, at most every 30 s; said once per connection)".

### Every message is checked on the server

- The player comes from the connection; a new association (connection, player) gets a new nonce. A message under another
  nonce is refused.
- Submit ids: a new id above the connection's high-water mark moves it first; a repeated or smaller id is refused and
  never runs.
- The window exists and `Visible(viewer)` is true now; the revision is the latest sent to this player (an older page's
  submit is refused "the page changed" and the new page is sent); the button is a button of that revision and the values
  are exactly the rows it sends; each value fits its row (kind, `MaxBytes`, one line, a whole number, one of the options).
- Limits per player: 2 submits a second, 8 queued, 1 running per window (closing the window and opening it again does not
  start a second one beside it), 4 windows open; a submit that waited 5 s is dropped unrun. Opens, and the list a hello
  answer asks for, 2 a second (burst 4): each open builds, seals and sends a page, so a flood of opens gets a short
  "too many windows opened" answer instead. Before the mod's `Submit` runs, the association, `Visible` and the revision
  are checked again.

### Secrets

Each Secret value is sealed alone with **HPKE (RFC 9180), mode_base, DHKEM(X25519, HKDF-SHA256) / HKDF-SHA256 /
ChaCha20-Poly1305** (KEM 0x0020, KDF 0x0001, AEAD 0x0003) to the server's key from Hello:

- `info` = `"kiln server-ui secret v1"` 0x00 mod id 0x00 window id 0x00 row id;
- `aad` = nonce ‖ id (u64 big-endian) ‖ revision (u64 BE) ‖ keyId ‖ the player's SteamID64 (u64 BE, the client's own login);
- the plaintext is the UTF-8 padded to the next multiple of 64 bytes with 0x80 then zeros (it hides the length).

A seal that does not open refuses the whole submit ("could not read the secret"). A frame replayed later, on another
connection, under another id or against another page fails the seal or the id. A player whose Steam id the server does not
know cannot send a secret (the client cannot seal without its own id either).

A `Sensitive` link's URL is sealed the same way to the client's per-connection key from HelloAck: `info` =
`"kiln server-ui link v1"` 0x00 mod 0x00 window 0x00 row, `aad` = nonce ‖ revision (u64 BE) ‖ the client key's id.

The crypto is Kiln's own managed code in Kiln.Blocks (constant-time X25519, ChaCha20-Poly1305, HKDF over .NET's
`HMACSHA256`), the same on the client and the server with no platform dependency (.NET has no X25519, and its
ChaCha20-Poly1305 is missing where the platform lacks it, such as under Wine). It is tested with the RFC 7748 §5.2/§6.1,
RFC 8439 §2.3.2/§2.5.2/§2.8.2, RFC 5869 A.1 and RFC 9180 A.2.1 vectors, and against .NET's own ChaCha20-Poly1305 and
HKDF for random inputs where the platform has them. It is not mod API.

### Keys

The server key is Kiln's, one per server: `kiln/data/kiln-network/server-ui-key` (32 random bytes, written once), made
at the first window or connection. It is owner-only from the moment it exists: file mode 0600 on Linux and macOS; on
Windows (and in a server under Wine) a protected ACL made together with the file, letting in the server's user, SYSTEM
and Administrators only, nothing inherited (Wine maps that ACL onto the file's mode: the user and its group, never
others). Where the ACL cannot be made, the file has its folder's permissions and kiln.log says so once. Deleting the
file makes a new one at the next start; clients take the key fresh at every connection. A client's key lives in memory
for its connection only.

### Nothing in logs

Kiln logs a submit as `server-ui: <mod>/<window>/<button> from <player> (steam <id>): N value(s), K secret(s)`. A Secret's
value or a Sensitive link is never logged, never put in a reply and never sent back; `ServerUiSecret` has no string form
(`ToString` is "[secret]", JSON refuses it).

## Capabilities

| Row | Side | What |
|---|---|---|
| `ui.server_windows` | server (and a hosting game) | the server half: kiln.net, the channel and the server key |
| `ui.server_windows.client` | client | the renderer: the overlay and kiln.ui.blocks' masked text fields |

Feature detection: `ServerUi.Available`, `ServerUi.CanShow(player)`.

### While the game is paused

The pause menu of a world hosted offline stops both worlds ([client.md](../client.md#mods-and-sides)). A window's messages
are sent on the client world's step and handled on the server world's, so nothing is sent or answered until the player goes
on. `Page` and `Submit` are never run from the menu's own thread to make up for it: they may touch the stopped world.
Until 0.2.0-dev.33.40 a window opened there (pause menu > **Mods** > **Server**) showed its title and nothing else. Now:

- The window says that the game is paused and which key opens it from the running game (the player's own Kiln menu key).
  Left open, it fills by itself at the first steps after the pause.
- However often it was opened during the pause, one `Open` goes out, and none for a window that was closed again.
- A button pressed during the pause is sent once when the game goes on, also when the player has closed the window
  meanwhile: its `Close` goes after the `Reply` (10 s at most), because a closed window's waiting submits are dropped. The same holds
  for any button whose window is closed before the button's message went out.
- A page or a button's answer that takes longer than 2 s says that the server has not answered yet, on every server
  (before, a window whose page did not come stayed empty). The window still asks again as above.

"Paused" is the game that hosts its world not having stepped for a second, with no Kiln or mod code holding the step. It
only picks the words. A mod has nothing to do for any of this.

## Not seen in a real game yet

The words of a paused or unanswered window (0.2.0-dev.33.40) have been checked in tests only.

The window drawn in the Kiln menu, the masked field and Open in browser under Proton and Windows have been checked on test
doubles and a lab server's scripted peer only.
