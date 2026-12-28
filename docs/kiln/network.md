# Kiln.Network: mod channels, the join handshake, mod sync

Forge's SimpleChannel + the FML handshake for Enshrouded. Transport and RE: `docs/re/network.md` (game channel 12
of the game's own connection: no extra port). Native: `kiln.net` (`native/core/abi/services/kiln_net.h`); managed:
`managed/services/Kiln.Network`. Tests: `mods/tests/net-test` + `tools/nettest/nettest.py`. Sample:
`mods/samples/NetSample`.

## Channels
```csharp
public sealed record Ping(long SentMs, string Text) : INetMessage<Ping>
{
    public void Encode(NetWriter w) => w.Int64(SentMs).String(Text);
    public static Ping Decode(ref NetReader r) => new(r.Int64(), r.String(512));
}

var ch = Network.Channel("mymod:main", version: "1")            // same name + version on both sides
    .Register<Ping>((m, ctx) => ctx.Reply(new Pong(...)), NetDirection.ToServer)   // ids in registration order
    .Register<Pong>((m, ctx) => Hud.Toast("pong"), NetDirection.ToClient)
    .RegisterJson(MyJson.Default.Settings, (s, ctx) => ...);    // JSON (source-generated) for convenience

ch.SendToServer(new Ping(...));             // client
ch.SendTo(player, msg); ch.SendTo(peer, msg); ch.SendToAll(msg, except: peer); ch.SendNear(pos, 30, msg);  // server
```
- Message ids: `Register<T>()` assigns 0, 1, 2… in call order; register in the same order on both sides, or pass ids.
- Codecs: `INetMessage<T>` (binary, `NetWriter`/`NetReader`: little-endian, varints, UTF-8 strings, bounds-checked),
  explicit `Register<T>(id, encode, decode, handler)`, `RegisterJson<T>(JsonTypeInfo<T>)` (source-generated) or
  `RegisterJson<T>()` (reflection: keeps an unloaded mod in memory for a second or two after a hot reload, see the
  remark on that method), `OnRaw((ctx, id, bytes) => …)` for unregistered ids.
- **A body can end in zeros your game never sent**, and your own format has to allow for it ("Padding" below).
- `required: true` (default): a client without the channel (or with another version) counts as missing it in mod
  sync. A peer that lacks a channel never receives its messages; sends to it return false.
- Keep the name within 128 bytes and the version within 64 (UTF-8): a longer one works only inside this game ("Limits").
- Threads: server side, handlers run on the tick thread and sends must be made there; client side, handlers run on the
  main thread (client world tick) and `SendToServer` works from any thread. Handlers run as the channel's mod.
- A channel belongs to the mod that opened it and closes when the mod unloads (clients get the new channel table).
- Opening your own channel again with the same version gives you the same channel. A name another mod holds, or another
  version, throws. One exception, as before 1.0: calls with no mod on their thread (a mod's own thread, a timer, the rest of
  an `await`, or Kiln itself) that name the same channel and version share it, also between mods. Since 1.0 each mod's
  handlers on it go when that mod unloads, and it closes when the last mod that opened it unloads.
- **When a channel can be used** (since 0.2.0-dev.32.1): `ch.Ready += peer => …` is raised when the channel starts to
  reach a peer: on a client the server (`peer.IsServer`), once its WELCOME (or a later channel table) has the channel
  under the same version; on a server a client whose game has it (its handshake, or its game opening the channel
  later). Client: main thread; server: tick thread; again after a reconnect. A channel opened while connected raises it
  at the next tick, so the opener can add its handler right after `Network.Channel`. A handler added when the channel
  already reaches the peer is not called for it: check `ch.ReachesServer` (client) or `peer.HasChannel(name)`
  (server). `SendToServer` still returns false before that moment, as it always did.
- **Hosted worlds** (since 0.2.0-dev.32.1): the server of a world the player hosts is the same process, with the same
  channels and ids, so the hosting game's link has every channel open here at once, both ways (`IsHosting` in
  Kiln.Client; the server's record of the host's own game, machine slot 0). Before, a channel opened after the WELCOME
  reached the hosted server only once the server's channel table came back over the game's own connection, a frame
  the game's receive loop could free (EMBER: `SendToServer` false for 16 to 20 s after entering a hosted world).

### Padding
The game's transport pads every frame with zeros to a multiple of 4 bytes, and Kiln cuts that only from a message sent in
several frames. A message of one frame reaches your `OnRaw` handler, your codec or your `INetMessage<T>` with up to 3 zero
bytes after your content, on a server and in a world the player hosts. Only the lab transport does not pad, so a lab peer
never shows it. `RegisterJson` cuts it itself.

- Know where your content ends (a fixed size, a length or a count), and take up to 3 zero bytes after it as padding. Do
  not ask for `r.End`, `r.Remaining == n` or `body.Length == n`: ask `r.Remaining >= n`, and after your content that
  what is left is at most 3 bytes, all zero.
- An optional last field (one added in a later version of your format): ask whether `r.Remaining` holds its size, not for
  `!r.End`. A field of 3 bytes or less can still be read out of the padding, so let zero mean that it is not there, or
  send a flag or a length before it.

```csharp
public static Move Decode(ref NetReader r)
{
    var move = new Move(r.Int32(), r.Single());
    var rest = r.Rest();   // the transport's padding, if any
    if (rest.Length > 3 || rest.IndexOfAnyExcept((byte)0) >= 0) throw new NetFormatException("trailing bytes");
    return move;
}
```

## Peers and events
- `Network.Peers` (server): every connected machine, Kiln or not. `NetPeer`: `Name`, `Player` (entity), `AccountId`,
  `State` (Connecting / Ready / Vanilla / Rejected / Closed), `KilnVersion`, `Mods`, `Properties`, `Warnings`,
  `RoundTrip`, counters. `Network.PeerOf(entity)`. `Network.Kick(peer, reason)` (dev.27): refuses a connection, the
  same way the gate refuses a client without Kiln; for players, `Players.Kick` and Kiln's ban list
  ([services/players.md](services/players.md#kick-and-ban-dev27)), checked on the server tick with `PlayerLoginEvent`.
- `Network.Server` (client): the server connection; `Network.ServerHasKiln`.
- Server events (event bus, tick thread):
  - `NetClientHandshakeEvent` (cancelable): a Kiln client's HELLO arrived. Fields: `Missing`, `Extra`, and `Refuse`,
    which starts as the policy's decision and may be changed, plus `Reason`. Canceling also refuses.
  - `NetPeerReadyEvent`: the handshake is done.
  - `NetVanillaClientEvent`: a client gave no proof of Kiln within `vanillaHoldSeconds` of finishing loading (on a
    build without the gate: it was in game for `handshakeTimeoutSeconds` without a HELLO). `Kick` may be changed.
  - `NetPeerLeftEvent`: the peer is gone.
- Client events (C# events, main thread): `Network.ServerReady`, `Network.Rejected(reason, details)`,
  `Network.ServerVanilla`, `Network.Disconnected`.
- `Network.SetHandshakeProperty(key, () => value)`: extra key/value pairs sent in HELLO and WELCOME. This is the seam
  for content hashes and config sync; the other side reads them in `NetPeer.Properties`.
  `Network.HandshakeProperty(key)` (since 1.0) reads back what is kept for a key as a `HandshakePropertyInfo`. Keys are
  kept by key alone, so the entry is whoever set the key last: this mod, another mod or Kiln. `Mod` names the mod (null
  for Kiln) and `Mine` says whether it is yours, from any thread of your code (your tick, a thread or a task of your
  own). `Provider` is your own provider, and only yours: another mod's or Kiln's code is never handed out. The read
  never runs a provider. It is null when nothing set the key, when the mod that set it unloaded, and for a late call
  from a mod that already unloaded.

## Join handshake and mod sync
1. The client's transport comes up (its GameClient has a socket for channel 12 toward the server). One second later
   Kiln sends **HELLO**: protocol, Kiln version, its loaded mods with side `both` or `client` (id, version, side), its
   channels (name, version, required) and its handshake properties. If nothing answers, HELLO is resent up to 3 times
   (3 s apart). A vanilla server logs one warning per HELLO (`invalid machine message on channel`) and nothing else
   happens. After the last try plus 4 s the client marks the server `Vanilla`.
2. The server compares. *Missing* means:
   - a loaded server mod with side `both` (not listed in `optionalMods`) that the client lacks or has in a version
     that fails `versionMatch`;
   - a required server channel the client lacks, or has in another version;
   - a different protocol;
   - since 0.2.0-dev.29, a server boot mod with side `both` that the client has in the same version, whose boot content
     differs ([Boot content at the join](#boot-content-at-the-join)): another mod for this client, like a version difference.

   *Extra* means a client mod with side `both` that the server does not have.
3. Policy (`modSync`):
   - not set (the default): as `warn`, except that a client without a currently loaded `side: both` mod that **states** `clients: "mod"` is refused, the same way as under
     `refuse`, with a message naming those mods. A value that only comes from `side` doesn't count, nor does `clients: "kiln"` (the server
     sends what's needed), nor a mod in `optionalMods`, nor a mod that is fault-disabled or unloaded (reloading a mod re-enables the check immediately on the next HELLO). Only `side: both` Kiln mods can be checked: the handshake doesn't list others.
   - `off`: no check.
   - `warn`, set in `network.json`: accept, with the differences as warnings in WELCOME.
   - `refuse`: if anything is missing, send **REJECT** (reason and list), then about 1.5 s later the game's own login
     failure (`kickReason`, default 1 = "Version"; the game shows that as "An update of the game is available…").
     Kiln on the client (Kiln.Ui) shows the server's name and the mods the REJECT names as a toast as soon as it
     arrives, over that dialog, and again when the game is back at its main menu: that is what tells the player which
     mods are missing. The same goes for every refusal, whatever the policy. A mod that is installed here in the server's
     version, but off [after errors](modding/faults.md#fault-policy), is named apart since 0.2.0-dev.33.41: it was switched
     off after errors, restart the game and join again. The server can't tell the two apart, so its own words
     (`Network.Rejected`) still say "missing".
   - Handlers of `NetClientHandshakeEvent` can override.
4. **WELCOME**: the server's Kiln version, policy, its `both` mods, the channel table `{id, name, version, required}`,
   the message limit, warnings and properties. Both sides then use the server's channel ids for the channels they
   share (same name and version). When channels open or close later, the server sends a **CHANNELS** update and the
   client re-sends HELLO.
5. Vanilla clients: see "Clients without Kiln" below.

The client's HELLO also carries `kiln.language` (since 0.2.0-dev.33.23): the language of its game texts, a lower-case key such
as `de-de` (`Game.Language`). A client sends the HELLO again when that changes, at its next ping (10 s), and the server's
Ready path replaces the peer's properties. The server reads it as `Players.LanguageOf(player)`
([players.md](services/players.md#a-players-game-language)) and passes on only a language key (anything else reads as null).
Older clients send no such property (null); older servers keep it in `NetPeer.Properties` and ignore it. It is optional: a
HELLO over its frame or its 256 properties goes without it first, so a HELLO that fit before goes as it did. In a hosted
world the host's own player is read from the hosting game itself, not from this property.

### A handshake in parts (since 1.0)
A HELLO, WELCOME or CHANNELS frame that would have to be shortened for one frame goes **whole in parts** between two 1.0
sides: over the frame, more than 256 properties, a property over 128 bytes of name or 4096 of value, or one of Kiln's lists
over its cap. The rule is one: it is offered exactly when the shortened frame differs from the whole. So a pack of any real
size joins with nothing cut, and a small pack sends what it sent before plus one property, `kiln.handshake.parts` = `1`,
in HELLO and WELCOME (where it fits). No mod code changes: `NetPeer.Mods`, `Properties`, the channels and the events read
the whole.

- **Frames.** The sender sends **OFFER** (what, id, length). The receiver sends **PULL** (what, id, offset) and gets up to
  8 **PART** frames from that offset; it pulls again until it holds the whole, and says so with a PULL whose offset is the
  length. Only then is the whole decoded and decided on: nothing happens on a part.
- **The join.** The client does not know yet what the server is, so it sends the OFFER together with the shortened HELLO. A
  1.0 server passes over that HELLO and pulls the whole one; a 33.x server ignores the OFFER (a frame type it does not
  know, without a warning or a penalty) and answers the HELLO as ever. A server answers a 1.0 client's HELLO with an
  offered WELCOME when its WELCOME would have to be shortened, and lets the player in when the client has all of it. A 33.x
  client gets one WELCOME.
- **Later updates** (a channel opened or closed, the language) go the same way. A new channel is not used before the other
  side has the message that names it. What a client changes while its HELLO is on its way in parts goes in one more HELLO
  after it, however much changed; a channel a mod opens on its own thread is announced at the client's next step.
- **While it arrives** the peer stays `Connecting`: the server holds it outside the world where kiln.net can hold a Kiln
  client, the vanilla clock does not run on it, and `PlayerLoginEvent.HasKiln` is true. Only that player waits: the others
  join as they would without it. The hosting player's own game is never held. A transfer gets `handshakeTimeoutSeconds`, at
  most 20 s; on the server a join's two ways share it, counted from the first OFFER. When it runs out, both sides log one
  line (`... its Kiln handshake did not arrive whole in 20 s (7985 of 45012 bytes)`), a joining client takes the server for
  a vanilla one and the server's vanilla rules apply to it. Offering again does not restart a join's clock.
- **A Kiln 33.x on the other side** gets what it got from 33.28: the shortened frame, with the warnings for what is left
  out (now said when it is known to be left out).

| Limit of a handshake in parts | Value | Why |
|---|---|---|
| Size of one whole | 1 MiB | 300 mods with 1,000 channels stay under 100 KB; it is the most one peer makes the other hold |
| Wholes being taken | one per connection, its memory grown as bytes arrive, freed at disconnect | an offer alone costs nothing |
| Mods, channels, properties in a whole | 65,535 of each | the 1 MiB is what bounds them |
| Parts per PULL | 8 (64 KB) | inside the game transport's packet pool and ack list |
| Part size | 900 bytes or more, except the last | a whole is at most about 1,200 parts |
| New wholes a server starts to take | one a second per peer (a later one waits) | offering again and again makes it do no more |
| WELCOMEs in parts to a player in the game | one on its way, one a second; the last HELLO's answer waits | each is the server's whole pack, and a HELLO is free |
| PULL again | after 2 s without a part | a lost part costs two seconds |
| Sending the same bytes again | at most 5 windows per whole, 2 s apart | a repeated PULL cannot make a sender flood |
| OFFER again | after 3 s, 3 times in all (a joining client: with its HELLO retries) | an offer lost on the way |
| Deadline | `handshakeTimeoutSeconds`, at most 20 s | under admission's 25 s hold and kiln.net's 30 s |
| Server's rate limit | OFFER, PULL and unasked PART take a token; the PART it asked for does not | HELLO is free, and so are its parts |

In a whole, a warning's or a refusal's text keeps its limits (256 lines of 2048 bytes), as do a mod's id and version (64
bytes) and a channel's name and version (128 and 64). A REJECT stays one frame and always arrives: it names the first
eight mods and how many more, with as many details as fit.

## Boot content at the join
Since 0.2.0-dev.29. `Mod.OnBoot` runs once per process, before the connection ([modding/onboot.md](modding/onboot.md)).
A setting it reads, such as the value of a resource patch ([modding/resource-patches.md](modding/resource-patches.md)),
gives each process its own game data, and config sync ([sync.md](sync.md)) comes too late to change it. Same mod, same
version, other settings: the server's values decide, while the player's game shows and predicts its own (More Flame
Altars on a server set to 8 altars, a player set to 4). So each side fingerprints what its boot generation committed,
and the server compares.

- **The fingerprint** of a boot mod with side `both`: SHA-256 over every document its boot generation committed for it
  (what its `OnBoot` staged, as lowered) and the `resourcePatches` of its `blocks/*.json`, made once when the generation
  is published. kiln.log: `boot: more-flame-altars: boot content 3f9a0c4be1d27756 (the join compares it with the other
  side's)`. It counts values, so these do not change it: object key order, directory enumeration order, spacing and line endings between JSON tokens, how a
  number is written (`1500`, `1500.0`), the mod's folder inside a path (an icon). Not in it: the mod's other files (its
  version stands for them) and the roles it ran for. String values retain their line breaks. Patches retain native application order
  (files by name, then patch keys within each file): reordering writes to the same field can change the result. A mod that is not a boot mod, one with side `client` or `server`,
  and a process without a boot generation have none.
- **On the wire:** the handshake property `kiln.boot` in HELLO and WELCOME, `<id>=<first 16 hex digits>` per mod, or
  `<id>=out` for a boot mod left out of this process's generation (its `OnBoot` failed, a dependency was out, a collector
  refused it, its content faulted later), comma-separated in id order. In one frame at most 2048 bytes: a mod that does not
  fit is not sent there and not compared (kiln.log says so once); between two 1.0 sides every mod goes
  ([in parts](#a-handshake-in-parts-since-10)). A process without a boot generation sends no such property, so its
  frames are what they were. A peer of 0.2.0-dev.28 or older neither sends nor reads it: it keeps a property it does not
  know in `NetPeer.Properties` and decodes the frames unchanged. The mod list stays `[id, version, side]`; an older
  decoder reads each entry by that layout, so a field there would break it, and properties are what it skips.
- **The decision** (server, in the hello's mod check, step 2 above): a mod both have in the same version, where both
  sent a fingerprint and they differ, is *missing* with the detail `<id> <version> (boot content differs: its settings or
  files differ from the server's; use the server's settings and restart the game)`. `modSync` then handles it exactly as
  a version difference of that mod:

  | `modSync` | Outcome |
  |---|---|
  | `refuse` | REJECT. The player's game shows: "The boot content of More Flame Altars on your game differs from this server's: its settings (or its files) differ. Use this server's settings of More Flame Altars and restart the game." The server logs `refusing <player> (...): more-flame-altars 1.0.0 (boot content differs: ...)` |
  | `warn`, or not set | joins; the WELCOME warning (the Kiln menu's Network page, the client's kiln.log) is "boot content of More Flame Altars (more-flame-altars 1.0.0) differs from the server's: its settings or files differ on this game. Use the server's settings of More Flame Altars and restart the game"; the server's `joined` line lists it |
  | `off` | no check |

  `NetClientHandshakeEvent.Missing` has the detail, so a handler can decide otherwise.
- **Not compared:** a side that sends no fingerprint for the mod (an older Kiln, not a boot mod there, `out`), a mod in
  `optionalMods`, a mod with side `client` or `server`, and another version that `versionMatch` accepts (the version
  rule alone decides: the operator lets other versions in, whose boot content may differ for that reason).
- **Left out on one side, committed on the other:** the side that left it out has not loaded the mod
  (`RestartRequiredBoot`), so the rules above decide (missing on the client, or extra on it). The server's line for the
  join says it, for example `(boot: more-flame-altars is left out of the client's boot generation and committed here)`.
- **What the player does:** take the server's settings of the mod (its file in `kiln/config`, from the server's
  operator or modpack) and restart the game. The boot content is made at the start, so a config sync or a reload of the
  mod cannot change it.

### Personal resource patches at the join
Since 0.2.0-dev.32.2. A resource patch marked `"personal": true` ([modding/resource-patches.md](modding/resource-patches.md#personal-patches))
is the player's own: the join can leave it out when both sides can. `kiln.boot` keeps its fingerprints exactly as
before (personal patches counted), so older peers compare what they always compared. Two more properties carry the rest:

- **`kiln.boot.personal`** (HELLO): `1`, this client compares boot content without personal resource patches (version 1
  of that comparison).
- **`kiln.boot.shared`** (HELLO): each mod's fingerprint without its winning personal resource patch documents, for
  exactly the mods of the same HELLO's `kiln.boot` and in its encoding, with `+p` after the digest of a mod whose copy has
  a personal patch: `<id>=<16 hex digits>`, `<id>=<16 hex digits>+p` or `<id>=out`, comma-separated in id order. Example:
  `lanterns=3f9a0c4be1d27756,more-looks=1dbe4ac66a60fec1+p`. Base rules, villager combat, gear rules and every other
  document still count.
- **`kiln.boot.shared`** (WELCOME): `selected` when the server compared those fingerprints for this client.

A client sends both HELLO properties or neither. It sends neither without a boot generation or when its Kiln.Host has no
such fingerprint for every mod of `kiln.boot`. In a HELLO of one frame it also sends neither when they do not fit the
property's 2048 bytes, or when the HELLO would exceed its frame or 256-property limit with them (after the registry fields
are cut): that offer is omitted whole, with one warning in its kiln.log. A HELLO in parts has no such budget. The server, for a HELLO with
`kiln.boot.personal` `1` and a `kiln.boot.shared` that is whole and well-formed, compares those fingerprints **instead of**
`kiln.boot` for every mod of the decision above (never both), and answers `selected`. A difference there is a boot content
difference as before, under the same `modSync` policy and handshake handlers. For a client that takes no parts, before
making its admission decision, the server checks that its complete WELCOME (including warnings and `selected`) fits the frame and 256-property limit. If
not, it logs one warning and instead uses the legacy comparison and existing policy; admission handlers still run once.
It sends the same frozen properties it checked, never a truncated confirmation or digest map.

Otherwise the server compares `kiln.boot`, personal patches counted. A `kiln.boot.shared` or `kiln.boot.personal` it does
not understand (an entry that is not one of the three forms, an id twice, another set of mods than `kiln.boot`'s, `out`
in one property and not in the other, another version, one of the two keys alone) is read as no offer at all, with one
warning in its log. When a compared mod's fingerprints differ there and either side's copy has a personal patch (this
server's own, or a client's offer it cannot select), the detail is `<id> <version> (boot content differs: personal
resource patches need Kiln 0.2.0-dev.32.2 or newer on both sides)`: the same `modSync` policy decides (REJECT under
`refuse`, a WELCOME warning under `warn` or not set, nothing under `off`), and `NetClientHandshakeEvent.Missing` has the
detail. A client that has a personal patch in a mod the server runs, and whose WELCOME has no `selected` (a server older
than 0.2.0-dev.32.2, or a HELLO/WELCOME that could not carry the negotiation), logs one warning: that server counts its personal
patches. A `kiln.boot.shared` value other than `selected` in a WELCOME is taken as not selected, with one warning.

The registry part (`kiln.registry.boot`, below) leaves personal patches out the same way, whatever the HELLO offered:
what the registry composes from a personal document (the rows of an older mod's patch below the registry's edits, or
the registry edits a mod built for the Gate's patch becomes) applies on this game and stays in its `registry.json`, and
each value, field digest and order digest of the part is the field composed without it, as a dedicated server (which
skips the document) composes it. A refusal of such an edit does not stop the part either. This projection does not rerun
`exclusive` or `yield` decisions: a shared edit refused or yielded because of a personal write is not restored. See the
[conflict-dependent shared-edit limit](modding/resource-patches.md#personal-patches).

### Registry boot values and order

Registry edits have a separate additive property, `kiln.registry.boot`, in HELLO and WELCOME:
`1:<64 lower-case SHA-256 hex digits of values>:<64 lower-case SHA-256 hex digits of order>`.
It does **not** change the existing `kiln.boot` hashes. A new peer compares this part only when both peers send a
valid version-1 property. An absent property (older managed or native Kiln), malformed property or unknown version
compares nothing; old peers ignore the new property and join exactly as before.

The native stage fingerprints successfully resolved, boot-routed registry fields whose mapping says a client needs
its own copy. It uses Kiln registry/entry/field names and the values actually written, not archive bytes, resource
addresses, game executable hashes, runtime live layers or report truncation. Server-only fields do not contribute.
The order hash covers participating mods and their resolved field contributions in registry load order; mods with no
participating boot edits do not contribute. A data pack's `gearRules` that the registry's boot back-end writes as a
front-end (0.2.0-dev.32, [registries README](modding/registries/README.md#older-paths-as-front-ends-020-dev32)) is no
registry edit here: it does not contribute, so a peer of 0.2.0-dev.31 with the same mods compares equal, and `kiln.boot`
compares the file as before. A field that a mod with side `server` or `client` writes (by any path) is
left out, because the other side never runs that mod; `kiln.boot` leaves such mods out too. A settings bound a mod widened
through `Settings.Set` or a SET mod through `Admin.changeSettings` (0.2.0-dev.32: the mod's `difficulty` layer from this
process's own `kiln/state/settings-bounds.json`, source `kiln.settings`) is left out the same way: the store is this process's,
never the other side's. The immutable start snapshot remains available as `bootSync` in
`kiln/state/registry.json` after world load and hot reload too. A `reload <id>` (or an `unload` and a `load`) whose new
`kiln.mod.json` changes the mod's `side` is refused (`RestartRequired: ...`, the running version stays; 0.2.0-dev.31.18), so
the side-`both` lists the join compares keep the sides this snapshot was made with.

Each side hashes its own fields, so a field that one side leaves out and the other keeps would make every join differ,
with nothing the player can change. A start therefore sends no `kiln.registry.boot` (and registry.json has no
`bootSync`) when it could not apply the client-held boot edits of its side-`both` mods as asked: such an edit was
refused (by this game build's mapping, by composition or by the write) or no write reached it, a refusal names no
field (a stage callback that faulted, a registry section that could not be read), the stage could not read the game's
base, or a side `server`/`client` mod or a settings bound writes a field that a side-`both` mod edits too. kiln.log says which (`registry:
this start's registry boot values are not compared at joins (...)`). Nothing is compared with that process then: the
mod-list rules and `kiln.boot` decide alone, as for an older peer. A side `server`/`client` mod on fields no
side-`both` mod edits does not stop the part.

The server compares the part only when both peers run the same side-`both` mods in the same versions. When the mod
lists differ, the mod-list rules above decide alone, as before: a missing required mod, a version difference, an
`optionalMods` entry the player lacks, another version that `versionMatch` accepts, or an extra client mod. One hash
over all mods cannot honour those rules per mod, so it does not try. Client- and server-side mods in the lists do not stop
the comparison.

A values mismatch reports **registry boot values differ** with instructions to use the server's modpack/settings and
restart. Since 0.2.0-dev.32 it names the registry and field: "The registry boot values differ from this server's in
difficulty.enemyDamageFactor.max and world.noBuildZones. Use the server's modpack and settings, then restart the game." (at
most four names, then "and N more"). A client's HELLO carries the part's fields as `kiln.registry.boot.fields`:
`1:<count>:<registry>.<field>=<16 hex digits>,...` in ordinal order, at most 2048 bytes (`count` is every field, also those
that did not fit), each a SHA-256 over that field's entries and values (registry.json `bootSync.fields`, the list index left
out of the name: `balance.xpPerLevel`). The server compares them with its own: a field whose digests differ is named, and so is
a field only one side changes when the other side sent every field it has. A client of 0.2.0-dev.31 sends no fields: the
message keeps its old words. A HELLO is one frame of the transport's (kiln.net refuses a frame over its max frame, 8,000
bytes or less): a HELLO the fields would push past it carries as many as fit, or none, and kiln.log says so once; the rest of
the HELLO is as before. The server's WELCOME never carries them (only the server decides, and its frame budget is the
required mods' list's); they change no decision. It uses the ordinary handshake missing-details/report line: REJECT under `modSync: refuse`, WELCOME warning
under `warn` (including the default), and no player warning under `off` (the line stays in
`NetClientHandshakeEvent.Missing`). The values cover the resolved value of every compared field, so when they match the
player's game runs what the server runs. An order or contribution difference alone (another load order, or a setting
that a later mod overrides) is then only named in the server's log line for that player (**registry boot edits or load
order differ**, with the same resulting values); it is never refused, warned about or put in `Missing`. This detects
data-only registry packs too, without requiring an `OnBoot` override. It does not transfer boot values or rebuild them
after joining.

**Which registries take part** (0.2.0-dev.32). A field is in the part exactly when a joining client must hold the same value
of it: its regmap row is boot- or hook-routed and `clientNeeds`, which the schema tells mod authors as `joinedClient: "restart"`
(regmap_check.py fails a row where the two disagree).

| Registry | In the part | Why the others stay out |
|---|---|---|
| `balance` | every writable field (32) | `flameLevelMax` and the four gear constants (`gear.*`) are read only: no edit, nothing to compare |
| `difficulty` | every bound (`<setting>.min`, `.max`) | - (a client hosting a world, or showing its settings, checks values against its own bounds) |
| `world` | `noBuildZones`, `playableAreas` (the lists whole) | - (each side's game keeps its own copy of the world scene: build checks and big-dungeon bounds on the client too) |
| `limits` | `maxAltars`, `giftingRange` (Kiln's hooks, no resource) | - (the client's own check of the altar count and the gifting distance answers through its own hook) |
| `items`, `recipes`, `abilities`, `skills`, `perks` | none | live fields: ContentSync carries the server's layer to a Kiln client (`joinedClient` now / worldLoad), so a client need not start with the same |
| `loot`, `drops`, `lootRules`, `randomLoot`, `creatures`, `arsenals`, `buffs` | none | server only (`serverOnly`): only the server rolls loot, runs creatures and applies buffs |
| `stations` | none | read only |

A ShroudForge or EML package's effect replayed through the registry (effect replay) is a registry edit of a stand-in mod: a
side that replays it and a side that does not differ here like any other edit.

### Effect replay at the join

Since 0.2.0-dev.32. A ShroudForge or EML package whose Lua a game update broke can be replayed from its recorded
effect ([registries README](modding/registries/README.md#effect-replay-of-shroudforge-and-eml-packages-opt-in-since-020-dev32)),
opted in per package on each side. Each side's start knows, for every package its change journal lists, whether its Lua
ran, it was replayed (and from which record) or its Lua failed and it was not replayed, and sends that in HELLO and WELCOME
as `kiln.registry.replay`: `1:` then `<who>=a` (ran), `<who>=f` (failed, not replayed) or `<who>=r:<16 hex digits>`
(replayed; the first 16 hex digits of the SHA-256 of the recorded effect it was replayed from: the record's fields and their
values, not its game build, side or time, so a server and a client replaying one effect agree), comma-separated in order of `who`
(`shroudforge:<id>`, `eml:<id>`), at most 2048 bytes in whole entries. A list that does not fit is cut to the first entries in
that order and ends in the part `+`, so the peer knows that a package after the last one listed is not known there (never
that the side does not have it); kiln.log says once when some do not fit, and those are not compared. `1:` alone: the start lists no package. A peer that sends nothing (an older Kiln, a start whose stage did not
run) compares nothing; an older peer ignores the property.

The server compares the two. For every package one side replays and the other does not, or both replay from different
records, it adds a line for the player to the WELCOME warnings (the Kiln menu's Network page, the client's kiln.log) and to
its log line for the join:

| Server | Client | Line (start) |
|---|---|---|
| replays | its Lua failed, not replayed | Effect replay differs: this server replays the recorded effect of big_stacks (ShroudForge package), whose Lua does not run on its game build; your game does not replay it (not opted in there, or no record of it). To match the server, opt it in on your game (Kiln Launcher, Conflicts page, Effect replay) and restart the game. |
| replays | its Lua ran | ... ; its Lua ran on your game instead. ... |
| replays | does not have it | ... ; your game does not have that package. ... |
| does not replay it | replays | Effect replay differs: your game replays the recorded effect of big_stacks (ShroudForge package); its Lua runs on the server (or: the server does not replay it, does not have that package). Its values on your game may differ from the server's. |
| replays | replays another record | Effect replay differs: this server and your game replay different recorded effects of big_stacks (ShroudForge package) ... |

WELCOME is one frame, so at most four such lines go to the player: the first three packages in full, then one line for the
rest ("Effect replay differs for 12 more package(s) too: a (ShroudForge package), b (EML package) and 10 more. The Conflicts
page (Effect replay) on each side shows what it replays.").

A difference alone never refuses a join (mechanism, not policy: live values reach a Kiln client through ContentSync, a
stand-in's included). When the registry boot values differ too ([above](#registry-boot-values-and-order)), the first such line
is added to that message, so a REJECT under `modSync: refuse` names the package. `modSync: off` shows no warnings, as for the
other checks; the server's log line still names them.

**Replay sync.** A server's operator (`"replaySync": true` in `network.json`) or a mod on the server
(`Network.ReplaySync = true`; false takes back only that mod's request, and a mod's request goes when it unloads) can turn on replay sync. Default: off, each game keeps
its player's own opt-ins. With it on, WELCOME also carries `kiln.registry.replay.sync` = `1`, the server's lines end "This server
syncs effect replay: your game opts it in too; restart the game to replay it.", and the joining Kiln client adds every package
the server replays that it has a record of (`replay/<stand-in mod id>.json` beside the file; a server's list never opts in a
package the client never recorded) to its own opt-in file (`kiln/data/content/registry/replay/opt-in.json`, the others it holds kept; a file it
cannot read is left as it is, and kiln.log says why), with one more WELCOME warning and a kiln.log line: "This server syncs
effect replay: your game now opts in big_stacks (ShroudForge package) as the server does; restart the game to replay it (from
your game's own record; without one nothing is replayed)". No record is sent: a client replays from its own record of the
package, under every rule a replay keeps (another game build than its record's, the same package files). The server's sync
wins over the player's own choice (0.2.0-dev.32): a package the player switched off (`false` in the opt-in
file, or the Conflicts page's toggle) is opted in too, and the line names it; the player can switch it off again after
leaving that server.

## NPC bodies at the join
Since 0.2.0-dev.31. An NPC block with a body of its own ([modding/npc-blocks.md](modding/npc-blocks.md)) is built by each
side's game at its start: model, skeleton, graph and motion sequences. A player whose game built it differently, or not at
all, would see another body or none, so the server compares what each side's start made **Ready**, not the mod list.

| Property (HELLO and WELCOME) | Value |
|---|---|
| `kiln.npcbodies` | SHA-256, lower-case hex, over the sorted lines `<mod>:<npc block>:<closure hash>` of this side's Ready bodies, joined with `\n`; empty when there are none |
| `kiln.npcbodies.count` | how many Ready bodies |
| `kiln.npcbodies.list` | the lines themselves, comma-separated, as many whole lines as fit 2048 bytes (at most 64), so a refusal can name the first body that differs; the hash and the count still cover every body |
| `kiln.npcbodies.pending` | only from a game with bodies waiting for its restart (`PendingRestart`; this version sends none, since a body defined in C# is refused): those `mod:block` keys, cut the same way |

The closure hash is the boot build's per-body hash (the canonical body and motion spec, the owned files' hashes, the
chassis layout); the rows come from kiln.knowledge's `native_manifest` (`"bodies"`). A peer that sends no
`kiln.npcbodies` (an older Kiln) counts as having no bodies: it joins a server without any and is refused by one with
them. The decision, server side, after the player-animation check:

- the same hash: nothing to say;
- another hash: refused with "This server's NPC bodies don't match your game's: the server has the NPC body
  `<mod>:<npc>` and your game doesn't" (or "your game has ... and this server doesn't", or "... is built differently on
  your game"), then "Join with the same mods, and restart if you just changed them.";
- a `kiln.npcbodies.pending` key: refused with a restart-required reason, whatever the hash;
- `modSync: off`: joins, and the server's log says `joins with other NPC bodies (modSync off)`. Such a player's game
  may crash on the first NPC whose body it lacks: the server sends that NPC's clone entity, and the game crashes on an
  entity of a template it doesn't have, as [Clients without Kiln](#clients-without-kiln) says for a vanilla client;
- a mod's `NetClientHandshakeEvent` handler cannot let such a client in: only `modSync: off` waives this check.

Not verified in a real game yet: the refusal reaching a real player's screen, and two real starts producing the same
hash for the same mod files. The decision is covered offline by `Kiln.Network.Tests` (`NpcBodyGateTests`).

## Clients without Kiln
A vanilla client crashes on the first entity of a template it doesn't have, about 2 s into its loading screen, so a
refusal that waits for a timer never arrives. Kiln therefore decides before the game sends it any world data.
Evidence: docs/re/network.md "Vanilla clients".

**What happens to a client that isn't proven to have Kiln:**
| The server has | `modSync` | Outcome |
|---|---|---|
| no mod stating `clients`, no Kiln-only template | any but `refuse` with required mods | joins as fast as without Kiln, nothing held |
| a mod stating `clients: "kiln"` or `"mod"` | `warn`, `refuse` | **refused**: held at most `vanillaHoldSeconds`, then the game's login error |
| anything required | `refuse` | refused the same way |
| anything | `requireKiln: true` | refused the same way |
| Kiln-only templates, nothing that refuses (`modSync: off`, or a mod that doesn't state `clients`) | | **let in** after the hold, without those entities |
| Kiln-only templates, and this build can't withhold them | any | refused, with a warning in kiln.log: letting it in would crash it |
| a skill tree that puts the game's nodes at other places (a hidden game node, a native node a mod adds, a game level slot another node uses; since 0.2.0-dev.32.37, kiln#236) | any but `off` | **refused** (Kiln.Skills' admission rule `skills.gametree`; kiln.log `game tree: clients without Kiln are refused (...)`): it would show the server's unlocks on other nodes |

**How, in order:**
1. A Kiln client's `kiln.net` sends a small proof frame (`KILN_NET_KNOCK`) on channel 12: 1 s and 3 s after the connection
   comes up, and once more in the same call that sends the game's Gameplay Ready. Loading time doesn't matter: Gameplay
   Ready can't go out before that last frame. Vanilla code never writes channel 12, so any frame from a peer proves it,
   including a HELLO. A vanilla server logs one warning per frame and ignores it.
2. Gameplay Ready is what starts the game's replication to a machine. The server reads channel 12 before the game's
   channels. A Gameplay Ready without proof is held when anything is at stake: no player entity, no world data.
3. The hold ends one of these ways:
   - proof arrives (the two frames are on separate reliable channels of one connection, so a lost packet can put the
     proof a little behind): the client goes on, never judged;
   - `vanillaHoldSeconds` (default 5, 1..20) pass: it counts as a vanilla client, `NetVanillaClientEvent` fires, and it's
     refused or let in;
   - it disconnects;
   - Kiln.Network never decides (it died): kiln.net refuses it after 30 s, or lets it in if this build can't refuse.
4. A refused client gets a REJECT frame, then 1.5 s later the game's login error (`kickReason`). A vanilla game frees the
   frame unread and shows the game's text for that error; there's no way to send it our own. A Kiln client shows our text.
5. A let-in client never gets entities of templates only Kiln has, or their children. It sees the world without them. If it
   turns out to have Kiln after all, what was held goes out at its content ack.

**An older Kiln client** (a HELLO but no proof frame). Its HELLO goes out after its client world's first step, and that
step follows the server's first tick (read from the logs, see docs/re/network.md). While it's held it gets no ticks, so
no HELLO comes. Where vanilla clients are refused it's refused too and shows: "This server's mods need Kiln on your game.
Join with the Kiln launcher, with an up-to-date Kiln." Where they're let in it joins after the hold; its HELLO then
works and it's treated like the Kiln client below. Not run on a real older client.

**A Kiln client that lacks a template.** The same crash would hit it, in two ways. Both are covered:
1. *A `clients: "kiln"` clone already live when it joins.* Its definition comes over the content sync, after replication
   has started. So Kiln-only entities are held back from every Kiln client too, until it has applied its content state. Then
   what was held goes out, and the entity arrives after its template. The wait is limited:
   - A client that answers nothing, or that failed or refused the state and stays connected, gets them after
     `definitionsWaitSeconds` (default 5).
   - A client whose world doesn't run yet answers "deferred": it has the state and applies it once its world runs. From that
     answer it has 120 s, so a slow load doesn't build the entity with the client's own template values, which it would
     keep. A newer state deferred too doesn't restart the 120 s. If it then fails or refuses the state, the 5 s count again
     (from the join, so they are usually over). A "deferred" that only comes after the 5 s changes nothing.

   Nothing on the client waits for what is held: kiln.net queues nothing for a held entity, it only keeps the entity's id and
   sends it whole later, so the loading screen ends as usual. Entities of the game's own templates are not held back, even
   when the server changed a template's values. A held entity lives on the server all the same: a hostile one could reach the
   player before they see it. While the game loads there is nothing to see anyway, and it answers right after its world starts.
   Why this and not asking again afterwards: nothing reaches the client early, so there's nothing to undo. Asking again would need
   the server to forget, for one entity, that it had already sent it, and the game has no such step.

   *A template added during play* (a mod loaded or reloaded while the client is in). A client's clear covers the Kiln-only
   templates there are at that moment. An entity of a template added later, or a child of one, is kept from it, even one
   spawned in the first step the template exists. Entities of the templates it already had keep going out. The server builds a content state with the
   new template within a second. Only an ack of the state it serves now clears the client again; an ack of an older state, from
   before the template, doesn't. Then the kept entities go out. Without the content channel (an older Kiln) there's nothing to
   wait for, and they go out at Kiln.Network's next tick. A client that doesn't ack gets them after `definitionsWaitSeconds`
   (120 s after a "deferred" answer).
   kiln.log: `net: peer 0x.. (slot N): entity E of the Kiln template <guid>, added after its last content ack, waits for its next
   one`, then `net: peer 0x.. cleared again: ... 1 kept-back entity goes out`.
2. *A template it won't ever have*: a `clients: "mod"` mod it lacks, let in by a `modSync` set to `warn` or `off`. The client's guard drops the create
   and any children, along the game's own failure path. kiln.log gets one line per template:
   `net: this game has no template <guid>, which the server uses: its entities aren't created here (first: <entity>). A server mod you don't have adds it.`
   **What the player sees:** that NPC, marker or creature isn't there, with no message at that moment. An entity of a Kiln-only template the client does have
   is logged once per template: `net: this game creates entity N of the Kiln template <guid> (TemplateInfo ...)`. The Kiln menu's Network tab already
   lists `server mod not on this client: <mod>`. Later updates of the entity are discarded without a log line.
3. *A block of a mod both sides have, left out on the client only* (since 0.2.0-dev.33.31, [modding/blocks.md](modding/blocks.md#a-broken-block-is-left-out-the-mod-goes-on)):
   the join doesn't compare `assets/cooked`, so nothing is said at it; the client's own kiln.log has the line about the block. The server's templates reach the client as
   content, so most often it has the template and lacks the model or the animation graph: it draws no body, or one that doesn't move, and doesn't crash (read in the
   client's code, docs/re/models.md "A model or graph that isn't there"; not seen in a running game). Without the template it is case 2.

If the guard's hook doesn't resolve on a build, the client behaves as before (this crash) and kiln.log says
`net: no guard on the game's create path on this build`.

**What is not covered, plainly:** only entities are withheld. A let-in vanilla client can still crash on a Kiln id inside
other data:
- Kiln items on its own character, equipped: the `apply_armor` crash (docs/re/content.md section 9);
- Kiln items in another player's hands, in a chest it opens, in a dropped pickup: 19 of the game's item lookups don't test
  the result. Not run.

So a server that lets vanilla clients in (`modSync: off`, or a mod that adds items and doesn't state `clients`) can still
crash them that way. A mod that adds items should state `clients`, and then the default policy refuses.

**Hot reload:**
- A template added while a vanilla client is in: withheld from its first entity; every check reads kiln.assets' current
  snapshot.
- A template's resource removed: still withheld. It stays registered in the world, so kiln.assets remembers it for the
  process (`resource_is_new` stays 1).
- A mod that makes the server refuse, loaded while a vanilla client is in: that client stays until it leaves, with
  templates withheld; the next join is refused.

**When a piece is missing on a build:** Kiln clients don't need either piece and are unaffected.
- No withholding (`net.withhold` off) and the server has Kiln-only templates: vanilla clients are refused under every policy, with a warning in kiln.log. kiln.assets
  not loaded means no Kiln-only template can exist, so nothing changes.
- No gate (`net.gate` off): nothing is held. A vanilla client gets the world at once, without Kiln-only entities, and a refusal only after `handshakeTimeoutSeconds`; until
  then it can crash on Kiln items, and kiln.log says so.

**Seen with a client without Kiln: the plain join.** A real game client without Kiln joined a Kiln dedicated server
normally, with Kiln-loaded native mods that all say `"clients": "none"` (MicDrop7, 2026-11-17, Kiln 0.2.0-dev.29.15:
Smart Workshop's test build and Creative Mode). **Not proven yet with a client without Kiln:** what this section
describes for a server with Kiln-only templates (the hold, its refusal, the let-in without those entities, and the two
hooks: the gate on the server and the guard on a client's create path) has run in labs only, not with a real game
client. A **Kiln** client's refusal has been seen in a real game: Kiln's toast, then the
game's login failure, back to the main menu and a rejoin afterwards (client build 1285601; see "Lab tests" below, last
paragraph, and docs/re/network.md "Runtime"). Lab results and the client checks still to run are in docs/re/network.md,
"Vanilla clients on a Kiln server".

## Entity holds
`NetEntityHolds` (since 0.2.0-dev.32.16; capability `net.entity_hold`; server side, tick thread) keeps one entity out
of chosen players' games: the server does not send it, nor its child entities (up to 8 levels down), to any player's
game except the host's own and those of the players the hold names, with Kiln or without. Players who join later are
held from it too. It is the per-entity, per-player form of the withholding above, on the same hook on the game's
replication queue (sigdb feature `net.withhold`).

| Member | What |
|---|---|
| `NetEntityHolds.Available` | `net.entity_hold`: kiln.net has kiln.net.holds (a process that serves a world) and its queue hook is in |
| `NetEntityHolds.Hold(entity, seenBy)` | holds `entity` back from every player's game but the host's and `seenBy`'s (player entities; null or empty: nobody's). Replaces this mod's earlier hold of it. `NetHoldResult`: `Ok`, or not with the `Reason` (1024 entities are held already; kiln.net refused it; the mod already unloaded) |
| `NetEntityHolds.Release(entity)` | lets this mod's hold go; true when it held it |
| `NetEntityHolds.IsHeld(entity)` | some mod holds it |
| `NetEntityHolds.HoldOf(entity)` | since 1.0, reads back this mod's own hold: the players its last `Hold` that was in place names, in id order (empty: kept from every game but the host's); null when this mod does not hold it. Another mod's hold of the entity is not in it |

How it works: when the game queues the entity for a player (it comes into the player's range, or it changes), kiln.net
keeps it back if the entity or a parent is held from that player's slot, and remembers it. Once nothing holds it from
that slot any more (`Release`, or a new hold that names the player), what was kept goes out from that player's own
replication job, as for withheld templates. Several mods may hold one entity: a player sees it only when every mod that
holds it names that player. A mod's holds go when it unloads; all of them when the server world stops (entity ids are
the world's, and are reused: release a hold when its entity is destroyed). A late call of a mod that already unloaded (an
await that resumes after the unload) holds nothing, lets nothing go and reads null: the same mod loaded again keeps its own
holds.

Limits:
- A game that already has the entity when the hold begins keeps its copy until the entity leaves that player's range or
  the player joins again: a hold stops what is sent, it sends no removal. Hold an entity when it is made, or before
  players come near it.
- At most 1024 entities are held at once, each hold naming at most 64 players.
- While any hold keeps something from a player, each entity the game queues for that player is looked up with its
  parents (at most 9 lookups). Not measured on a busy server yet.
- Not run in a game or a lab yet (host tests: native/services/net/tests/holds_test.cpp, managed
  Kiln.Network.Tests/EntityHoldsTests.cs). Evidence: docs/re/network.md "Entity holds".

Native plugins: `kiln.net.holds` v1 (`kiln_net_holds.h`: `hold`, `release`, `status`), the table `NetEntityHolds`
uses; it holds one set per entity, so a plugin that shares entities with mods should go through Kiln.Network. Kiln uses
it for `AltarClass.Hidden` (docs/kiln/services/rule-zones.md "Altar classes").

## Admission
Since 0.2.0-dev.28 one internal class, `NetAdmission` (`managed/services/Kiln.Network/Admission.cs`), is the only code
that sets kiln.net's gate, lets a held peer into the world or refuses a joining one. Kiln's own services register
**requirements** with it; there is no mod API (only the per-peer counters below are public). With no requirement
registered, the gate behaves exactly as before: the three built-in rules of [Clients without Kiln](#clients-without-kiln)
(the mod list not known yet; a vanilla client refused; a vanilla client held for proof) run unchanged on it.

| Requirement | Registered by | What it does |
|---|---|---|
| mandatory protocol (`SetMandatoryProtocol(name, version, …)`) | a service whose clients, Kiln or not, must speak a channel | a client without that channel at that version is refused in its hello, before Welcome, under every `modSync`; a Ready client that announces its channels again without it is refused; a vanilla client is refused. Enabling it answers `Ok=false` (not installed) while a connected peer lacks it (`PeersLacking`) |
| join hold (`HoldJoins`) | a service that must finish something before anyone enters (18's policy change) | no peer is let in while it lives; at its deadline it ends with an error line |
| peer hold (`HoldPeer`, from an `OnJoin` decider) | a service that needs one client's acknowledgement first (18's late join) | that peer stays out until the hold ends; at its deadline the peer is refused with the holder's reason |
| `OnJoin` decider `kiln.stationmenus` (since 0.2.0-dev.31) | Kiln.Content while a station menu exists or the mods' menus are not declared yet ([sync.md](sync.md#station-menus)) | a Kiln client without `kiln:station-menu` v1 is refused after its hello, before the world, under every `modSync` ("station-menu protocol1 required"), and one in the world that announces its channels again without it; until the mods' OnLoad and blocks pass are done each joining Kiln client is held (25 s at most). A client without Kiln is not concerned (not a mandatory protocol: it never gets a mod's own station) |
| vanilla condition (`Require`) | a service that keeps vanilla clients safe only while something holds (15's item remap) | while it answers false, vanilla clients are refused |

**Order for a joining peer:** hello → built-in checks (mods, channels, world tables, player graph) → mandatory protocols →
Welcome → every `OnJoin` decider → holds end → let in. A refusal at any step sends REJECT with the reason (a Kiln client
shows it), then the game's login error 1.5 s later. Each hold has a deadline of at most 25 s, under kiln.net's own 30 s
limit for a held peer; it is never extended.

**Hold all.** While a requirement must decide Kiln clients (a hold, a decider or a mandatory protocol), kiln.net's gate is
in mode `KILN_NET_GATE_HOLD_ALL` (`kiln_net.h`, kiln.net since 0.2.0-dev.28): every Gameplay Ready is held, a proved
one's too, and only Kiln.Network's release (or a kick, a lower mode, the 30 s limit) ends it. The controller looks at the
held peers every step while a requirement lives and lets a peer in as soon as no hold is left on it: a compatible client
waits at most one step for that. When the last requirement goes, the gate returns to its default mode and kiln.net lets the
proved peers it holds go by itself. A kiln.net without the mode (`KILN_NET_GATE_CAN_HOLD_ALL` missing) makes `HoldJoins`,
`HoldPeer` and `OnJoin` throw `KilnUnavailableException("net.gate.hold_all")`; a build without the gate hook makes them
throw for `net.gate`, and `SetMandatoryProtocol` answers `Ok=false`. Capability rows: `net.admission`, `net.gate.hold_all`.

**When the login error cannot reach a refused peer** (kiln.net since 0.2.0-dev.28): kiln.net refuses the peer for good
first (`KILN_NET_PEER_REFUSED`: until it leaves, its Gameplay Ready is never processed, whatever the gate's mode). If the
game's login failure is not on the build or faults, kiln.net ends the peer with the game's own session kick instead
(sigdb feature `net.disconnect`, dedicated server only): what an admin's kick does. The game sends the machine its kick
message and closes its connection about a second later, the way it drops a peer that timed out; the peer then leaves
like a kicked one. If it is still connected 10 s later, kiln.net sends the session kick once more. Without
`net.disconnect` (a hosted world, or a build where it did not resolve), or when that faults too, the peer stays connected
but **blocked** (`KILN_NET_PEER_BLOCKED`): no world data until it leaves. kiln.log says so once
(`admission: … is refused, but this server cannot end its connection …`), the Network page lists it (`blocked: …`),
Kiln.Network does not try the kick again, and 30 s after kiln.net reported it blocked (kiln.net's own hold limit) it no
longer keeps the gate in "hold all": kiln.net's refusal keeps it out on its own. A peer the session kick ends is listed
as `ending: …` until it is gone. What a real client sees when the session kick ends it (expected: the game's own "kicked"
message) is not verified; the lab peers of `nettest` are UDP fakes with no game connection.

**While held**, a Kiln client keeps its channel-12 frames in both directions (a Welcome, a mod's message and its answer):
that is how an acknowledgement reaches the server before the client enters. It has no player entity yet
(`NetPeer.Player` is `None`). Measured on the lab transport; what a real client shows while held (its loading screen) is
the guided check `15a-hold-kiln`.

**Per-peer counters** (public): `NetPeer.FramesIn` and `NetPeer.FramesOut` count the channel-12 frames from and to a peer
(server side; on a client the server's link). A client without Kiln has `FramesIn` 0 and `FramesOut` 0, or 1 for the
REJECT its game discards. `NetPeer.BytesIn` (data message bytes received) and `BytesOut` (frame bytes sent) existed
before.

**Status:** the Kiln menu's Network page lists every requirement (holder, reason, deadline left) and each held peer with
the holder that keeps it; kiln.log has a line for each requirement that comes or goes (`admission: …`) and for each held
peer and its holder (`admission: proved peer lab-5 (0x80000005) held by …`). The content definitions wait (withholding
Kiln-only entities until a client's content ack) is not admission: the page lists the peers that wait for it, and it
works as described above.

## Without the mod on the server (since 1.0)
A channel can ask to reach the other players when the server cannot take it: `channel.UseHiddenLines()`. It applies on a
server **without Kiln**, and on a Kiln server **without this channel**. Then:
- `SendToServer` sends the message to every other player who has the mod, over [hidden chat
  lines](services/chat.md#hidden-lines-since-10); the server only passes the lines on. It answers false when it could
  not queue it: not in a world, too big, too many waiting, or a game build without hidden lines.
- On the other games the message's handler runs if it is registered for a client (`ToClient` or `Both`), with
  `NetContext.OverHiddenLines` true and `NetContext.Player` the sending player (`EntityId.None` when that game does not
  know it). Handlers written for the server run nowhere, and `Network.ServerReady` is not raised: react to
  `Network.ServerVanilla` for the mod's own "no server half" state.
- `ctx.Reply` to such a message goes to every player.
- On a server that has the channel nothing changes, and **messages from hidden lines are ignored**, so no player can send
  what the server would.

Read `channel.UsesHiddenLines` (asked), `channel.SendsOverHiddenLines` (in use now) and `HiddenLines.Status`.

**Trust nothing that comes this way.** Another player's game sent it, and any program on their PC can send its own;
every player's computer gets every line. Send nothing private. A message and its header (the channel's name and version)
fit 4096 bytes, and a game sends only a few lines a second (about 150 bytes each), so this suits a ping or a small state,
not bulk data. A player without the mod sees what the [hidden lines page](services/chat.md#hidden-lines-since-10) says.

## The contract (dev.27)

Kiln.Network follows [the API contract](modding/contract.md).

- **Capabilities.** `kiln.net` (the core's row) and its sigdb features (`net.client_guard`, `net.disconnect` (dev.28),
  `net.gate`, `net.kick`, `net.players`, `net.transport`, `net.withhold`), lowered at Kiln.Network's start (the first service tick) when
  kiln.net is missing; `players.kick` and `players.bans` (managed, PlayerGate, at the same start).
- **Errors.** Nothing throws for a missing transport (channels open, sends return false, peer lists are empty);
  `Network.Kick` throws `KilnUnavailableException` naming `players.kick` (dev.27).
- **Sides and threads.** `[ServerOnly]`: `Peers`, `PeerOf`, `Kick`, `ServerId`, `ServerName`, `Advertised`,
  `RefreshRequired`, `NetChannel.SendTo(EntityId, ...)`, `SendToAll`, `SendNear`. `[ClientOnly]`: `Server`,
  `ServerHasKiln`, `ServerAdvert`, the four client events, `NetChannel.SendsOverHiddenLines`, `NetChannel.SendToServer` (also `[AnyThread]`, as the
  remarks say). `[TickThreadOnly]` where the code checks it: `NetChannel.SendNear`, `ConfigSync.CheckRoundTrip`.
  **Not marked:** the server's other sends, which the remarks ask for on the tick thread but which do not check it: a
  mark would give code that works today a new analyzer warning.
- **Results and events.** No result record here (`KickResult` is Kiln.Players'); Kiln.Network writes no world state,
  so it has no change event of its own.
- Tested offline: `managed/tests/Kiln.Contract.Tests/NetworkContractTests.cs` and the conformance rules.

## Steam peer messages (`SteamMessages`)
Since 0.2.0-dev.30.3 (mod API 0.2.13). A mod's own Steam networking messages between game processes, by Steam id:
separate from the game connection and from the channels above. It works on a game client (the player's Steam user) and on
a dedicated server (the GameServer interfaces); the game pumps Steam's callbacks, Kiln never initialises or pumps Steam.
Native side and every rule: [services/net-steam-messages.md](services/net-steam-messages.md). Prefer channels when the
players are on the same server: Steam messages reach anyone by Steam id, outside the game's admission, so treat every
message as untrusted.

```csharp
// kiln.mod.json: "steamMessages": true (Kiln.Sdk: <KilnSteamMessages>true</KilnSteamMessages>)
var open = SteamMessages.Open(4100, 4103, answerSessions: true);   // a lease on Steam channels 4100..4103
if (!open.Ok) { Log.Info(open.Reason!); return; }                   // Taken, NotPermitted, ClosedForExit, Fault
using var lease = open.Lease!;                                       // closes at Dispose or the mod's unload
lease.SetAcceptPolicy(SteamAcceptMode.Listed, [friendSteamId]);     // who may start a session with this process
lease.Send(friendSteamId, 4100, Encoding.UTF8.GetBytes("hello"));    // SteamSendFlags.Reliable by default
var buffer = new byte[SteamMessages.MaxMessageBytes];
for (var r = lease.Receive(4100, buffer); r.Ok; r = lease.Receive(4100, buffer))
    Log.Info($"{r.Message.Sender}: {Encoding.UTF8.GetString(buffer, 0, r.Message.Length)}");
```
- **Opt-in.** Only a mod whose kiln.mod.json says `"steamMessages": true` (`ModInfo.SteamMessages`) opens a lease;
  `Open` throws `InvalidOperationException` for any other mod, outside mod code and in `OnBoot` (open leases from
  `OnLoad` on), before anything is called.
- **A lease is the mod's own.** It belongs to the mod that opened it: kiln.net checks the mod's owner on every lease call,
  closes the mod's leases when it unloads, and `SteamMessageLease` never shows its handle. A closed lease answers
  `LeaseClosed` and never calls Steam; `Dispose` is idempotent, any thread.
- **Channels.** Leases own inclusive ranges of Steam message channels (0..65535), never overlap (across every mod and
  Kiln's own runtimes), and at most 16 are open in the process (`Taken` otherwise; an overlap with another mod's lease
  names it).
- **Sessions.** Steam accepts a session with a peer this process sent to first. To hear from a peer that writes first,
  open one lease with `answerSessions` and set its accept policy (`None`, `Any`, `Listed` with up to 256 Steam ids), or
  accept a pending request with `lease.Accept(steamId)`. One session-answering lease at most; closing it sets `None`.
  `lease.AcceptMode` and `lease.AcceptedIds` (since 1.0) read the lease's policy back: the mode and the `Listed` ids (a
  copy, in the order given) of the last `SetAcceptPolicy` kiln.net kept. `None` and empty before any, on a lease without
  `answerSessions`, and once the lease is closed. A `SteamNotReady` answer kept nothing (the policy from before stays); a
  `Fault` after kiln.net wrote the policy keeps it. Whether Steam's callback answers now is `SteamMessages.Status`.
- **Sizes.** Send 0..524,288 bytes (`MaxMessageBytes`; more throws). `Receive` takes at most one message per call into
  your buffer; one bigger than the buffer is taken and `Dropped`, so a `MaxMessageBytes` buffer never drops for size.
  Nothing is buffered by Kiln: a message waits in Steam's queue until a `Receive` on its channel takes it.
- **Results.** `SteamLeaseResult`, `SteamSendResult` (with Steam's EResult), `SteamReceiveResult`, `SteamAcceptResult`,
  `SteamPolicyResult`, each with `Ok`, `Reason` and `Refusal` (`SteamMessagesRefusal`); the per-message results are
  structs, so sending and receiving allocate nothing. Bad arguments throw `ArgumentException` before any call.
- **Availability.** Capability `net.steam_messages`: `pending` until a call first finds Steam ready, then `available`.
  `SteamMessages.Available` says whether it works now; `SteamMessages.Status` never throws. `Open` throws
  `KilnUnavailableException` only when the row is unavailable (safe idle, kiln-net.dll not started, steam_api64.dll or an
  export missing) or this Kiln has no Steam messages; while it is pending a lease opens and answers `SteamNotReady`.
- **Threads.** Every member: any thread, never waits. After the game begins to close Steam, calls answer as when Steam is
  not there (`ClosedForExit`) without calling Steam.
- Tested: `managed/tests/Kiln.Network.Tests/SteamMessagesTests.cs` over a fake kiln.net; the native side's host tests and
  a two-process test over a stand-in Steam library. Not run with real Steam yet.

## The Gate in multiplayer: `kiln:gate` and `GateRequestEvent` (0.2.0-dev.32)

The server owns every shared instance registry (creatures' health and attributes, players' progression, items' values,
the world's time and weather, pets: [the Gate](services/gate.md)). A client's Gate has views of it and sends requests;
client-only kinds (camera, UI, local visuals) are the client's own and never reach anyone else.

**Requests.** A client mod's `Gate.Write` of a server-owned field (native mods: `kiln.gate` `request`, or `write` on a
client) becomes a request on the channel `kiln:gate`. On the server Kiln raises `GateRequestEvent` (tick thread). Kiln
applies nothing by itself: **a request is written only when a server-side mod calls `Accept()`**, and any mod's
`Refuse(reason)` vetoes it. An accepted request runs under the accepting mod's owner at the next Gate turn, exactly like
that mod's own write, and reports name it `client:<account id> via <mod>`. The client's ticket gets the outcome:
`APPLIED`, `CLAMPED` (a hold changed it), `REFUSED` with the reason (`gate:server_owned` when no mod accepted it,
`gate:refused_by:<mod>: ...`, the Gate's own refusals), or `UNCERTAIN` when the server's Gate gave none within 12 s.

```csharp
[Subscribe]
private void OnRequest(GateRequestEvent e)          // server
{
    // players may set their own stamina through my-mod's client side, nobody else's
    if (e.Mod == "my-mod" && e.TargetsSender && e.Field == "attributes.stamina") e.Accept();
    // Players may summon their own pets.
    if (e.Registry == "petState" && e.Kind == GateRequestKind.Action && e.Field == "summon" && e.TargetsSender)
        e.Accept();
}
```

| Member | Meaning |
|---|---|
| `Sender`, `Player` | the client, its player entity |
| `Mod`, `Source` | the client mod that asked and its label, as the client sent them (another machine: may lie) |
| `Ref`, `Registry`, `Key`, `Field` | `creatureState[e:4711.3].attributes.stamina`, split |
| `Kind`, `Op`, `Value`, `Arguments` | `Once` or `Action`; `Set`/`Add`/`Mul`; a `bool`, `long` or `double`; an action's JSON |
| `TargetsSender` | the key names the sender's player entity, character or a pet of that character. An explicit `request.pet` must match. Unknown or ambiguous pet keys and tame attempts give false |
| `Accept()`, `Refuse(reason)`, `AcceptedBy`, `Refusal` | the decision (the first accept names the owner; a refusal always wins) |

Without the `TargetsSender` check, the handler can accept actions on another player's pet.

A client never gets more than it may: raw writes, writes applied at once and GUID values are refused before the event,
and so is a request for a client-owned field (camera, UI: each client's own Gate), `gate:client_owned`;
a request is bounded (ref 512 bytes, arguments 64 KiB, a mod id); more than 32 requests a second from one client (a
burst of 64) are refused `gate:rate_limit`. Without the channel (an older server, a server without the Gate) the
client's Gate refuses such writes `gate:server_owned`; requests not sent when the connection closes are refused
`gate:no_channel`.

**Views.** Values the game replicates itself (health, transforms) reach clients as they always did. What only Kiln knows
(holds: which mod pins or bounds a field, and the bounds) goes over `kiln:gate`: each peer gets the holds of the keys in
its interest set (its own player entity and character, the world, entities within 64 m of its player), as numbered
updates with the changes since the last one, at most 4 KiB a second (what does not fit waits and then goes in its newest
state), and one snapshot of at most 64 KiB when it joins. Nothing is built or sent while no mod holds anything. A
client takes an update only right after the one it names; after a lost one it asks to be started over (at most once a
second). Only the join snapshot is extra: a start-over's snapshot comes out of the same 4 KiB a second, so the updates
after it wait until that is paid back. A client's `Gate.Read` and reports then show the server's holds and owners for those keys.

**Wire** (`kiln:gate` v1, not required): message 1 client to server: `str request` (JSON: `v`, `ticket`, `ref`, `kind`,
`op`, `value`, `json`, `removal`, `flags`, `mod`, `source`); 2 server to client: `u64 ticket, u32 outcome, str
reason`; 3 server to client: `str update` (JSON: `v`, `seq`, `prev`, `reset`, `gone[]`, `set[]`, each entry `r`
registry, `f` field, `k` key words, `h` holds with `m` mod, `k` kind, `lo`/`hi`, `g` generation); 4 client to server:
`u8 0`, start me over.

**Hosted worlds.** A client that hosts runs the server's Gate for its world and a client Gate for its own game in one
process; its own game is a connection like any other.

**Tested** offline: `managed/tests/Kiln.Network.Tests/GateNetTests.cs` (the decision, the veto, the rate limit, outcomes
and the 10 s timeout, interest sets and the byte budget, the client's side) and the native half's host tests
(`native/core/tests/test-gate-net.sh`: the request codec against a hostile client, the outbox, view updates and the
client's store, the table on the core's seams). Not shown in a real game yet.

## Limits
- **Between two 1.0 sides** a HELLO, WELCOME or channel table has one size limit, 1 MiB
  ([in parts](#a-handshake-in-parts-since-10)). The limits below are those of **one frame**: what a side gets that takes no
  parts (33.x), and what a HELLO or WELCOME must fit to go without them.
- In one frame a handshake property is at most 128 bytes of name and 4096 bytes of value (UTF-8), 256 of them in all.
  Every released Kiln refuses the whole frame for one over that, and the player then gets no Kiln at all. So a property
  over a limit (a mod's `SetHandshakeProperty`, another service's) is not sent to a 33.x side, and kiln.log names it and
  its size once; past 256 only properties that mods set are left out. A reader leaves an older peer's out (and says so once
  per connection) instead of refusing the frame: what compares it takes that peer as not having sent it. Kiln's own lists
  stay inside: the player states' names and the NPC bodies' lines 2048 bytes (whole entries), the doors' list 1024, the
  building materials' ids and pools 4096.
- The handshake carries a channel's name up to 128 bytes and its version up to 64. `Network.Channel` opens a longer one
  too, but only inside this game: single player and the hosting player's own game have it, no other game or server learns
  of it, nobody is refused for lacking it (`required`), and kiln.log says so once. Until 0.2.0-dev.33.27 it threw past 128
  characters, and one between 128 bytes and 128 characters cost every player the handshake.
- A mod's version over 64 bytes goes as its start and a digest of the whole (`1.0.0+...~1a2b3c4d`), so two builds that only
  differ past the cut are still two versions. A warning or a refusal's reason is cut to 2048 bytes, at most 256 lines.
- A HELLO of one frame: over it go, in this order: the registry's field names (cut to what fits), the name lists (the
  largest first, the material ids last), `kiln.language`, then the offer to compare boot content without personal resource
  patches, and last of all the list of doors with an animation of their own (since 1.0). Only the last two can change a
  decision: the server then compares boot content with those patches counted, and refuses a player whose doors are not all the
  same as its own, because it cannot tell which differ. A WELCOME over it goes without name lists, with fewer warnings and last
  without the list of doors; a REJECT with fewer details.
- Mods and channels are never left out. With Kiln's own channels (about 60) and properties, a HELLO of one frame holds
  about 80 mods with one channel each, 50 with two or 20 with six (30 bytes per mod and 37 per channel, for an id of 22
  letters and a channel name of 31). Towards a 33.x side one over that cannot be sent: the player's kiln.log says so once
  per connection, with the number of mods and channels, and Kiln stays off on that server. A server whose WELCOME is too big
  for a 33.x client says it once per player. Between two 1.0 sides the same pack goes in parts.
- A server that cannot read a player's HELLO says so once per connection (Kiln stays off for that player). That client
  only sees no answer and takes the server for a vanilla one; a client that cannot read the server's WELCOME says that.
- Game frames are zero-padded to 4 bytes. Kiln trims the padding in fragments and JSON messages; its own binary
  channels allow up to 3 zero bytes after their content, and a mod's own format has to ("Padding" above). Since
  0.2.0-dev.33.34 a one-frame message of exactly a size limit is no longer dropped for its padding, and the handler gets
  it cut to the limit.
- Frames up to kiln.net's `max_frame` (8000 bytes, under the game's 8192 per message on channel 12). Bigger messages
  are split into FRAGMENT frames and reassembled.
- `maxMessageBytes` (default 256 KiB) is the largest message in either direction. A channel can set a smaller limit.
- At most 16 messages may be half-received per peer; an incomplete message is dropped after 15 s.
- Per client, server side: token buckets of `messagesPerSecond` (default 200) and `bytesPerSecond` (default 512 KiB),
  each with a 2 s burst. Excess is dropped. `floodKickDrops` (default 2000) drops within 10 s kick the client.
  kiln.net adds its own per-peer cap underneath (2000 frames/s, 4 MiB/s) and bounded queues.
- No frame is lost to the game's own receive loop any more (since 0.2.0-dev.32; the limits above still apply). Before, a
  frame that arrived while the game's own receive loop ran was read and freed by the game: silently on a client, with
  `Received invalid machine message on channel 'Debug'` in the server's game log. Nothing in Kiln counted it. Most of all
  it hit the frames a server sends right after a client's handshake (the client is loading the world then), and a few
  client-to-server frames per session. The fix is on the receiving side: a client on an older Kiln still loses
  server-to-client frames that way, also on a server with 0.2.0-dev.32 or later.
  kiln.net now reads its channel at the game's read too: `net: N Kiln frame(s) so far came while the game's client|server
  loop ran: Kiln read them there` in kiln.log (the first, then every 1000th). A build without the sites logs `no hold on
  channel 12` and behaves as before (docs/re/network.md "The game's loops read channel 12 too").
- A frame the game refuses for now (its bandwidth budget) waits in the server's retry queue, in order behind that
  peer's earlier frames, for at most 2 s; at most 8192 frames wait in all. A fresh refusal holds the frames queued
  after it for every peer until the next retry; a frame still refused 250 ms after it was queued (a frozen client)
  holds back only that peer's frames, and the other peers' go past it (before 0.2.0-dev.32.1 it held them
  all until they expired too). `SendTo` has already returned true for a frame
  that waits. If the game still refuses it after 2 s, or the peer is gone, the frame is dropped and the sender is not
  told: it counts in `NetworkStatus.SendFailures` and in the peer's "refused by the game" in kiln.log's traffic line,
  and since 0.2.0-dev.32.1 every drop is in kiln.log: `net: N Kiln frame(s) to peer 0x81 ('name') dropped: ...`, at most
  one line a second per peer (the drops in between are summed into its next line; a client's frame too big for its
  socket is logged the same way). `SendTo` returns false when the queue is full. On a client, `SendToServer`'s frames wait in its outbox (8192
  frames, 32 MiB) until the game takes them, and are dropped at a disconnect; a full outbox makes it return false. So a
  true result means queued, not delivered: a message that must arrive needs an answer from the other side and a resend
  until it comes, as the server windows' hello and, since 0.2.0-dev.33.4, their window list and the reply to a submit do
  (`services/server-ui.md`).
- Kiln pings Ready peers every 10 s (`NetPeer.RoundTrip`).
- The NPC speech and dialog join snapshot (`kiln:npcspeech`, `kiln:npcdialog`) is such a message too: since
  0.2.0-dev.33.4 a game that says `kiln.npc.snapshot_ack` = `1` in its handshake confirms it, and the host sends it again
  until it does (`services/npc-speech.md`, "The join snapshot is confirmed").
- Shutdown (since 0.2.0-dev.31.13): once the game's shutdown begins (its `Trigger gameflow shutdown` line: Ctrl+C,
  the console's quit, a game client quitting), kiln.net sends nothing more, to any peer, and drops what waits; from the
  server world's stop until the next world starts, the server role sends nothing. Channel 12 is still read and freed
  then (the game never holds a Kiln frame), but nothing is delivered. `Send` returns false. kiln.log logs each
  peer's Kiln traffic when it goes and when the server world stops (`Kiln frames in N (B bytes), out N (B bytes),
  N dropped, N refused by the game`).

## `kiln/config/network.json` (server)
```json
{
  "modSync": "warn",          // off | warn | refuse; leave it out for the default (see Policy above)
  "versionMatch": "exact",    // exact | major (semver major; 0.x: same minor) | any
  "requireKiln": false,
  "replaySync": false,        // joining Kiln clients opt in the packages this server replays (Effect replay at the join)
  "optionalMods": [],
  "kickReason": 1,            // the game's login error shown to refused players (1 Version, 5 Generic)
  "handshakeTimeoutSeconds": 20,  // in game without a HELLO, only on a build without the gate
  "vanillaHoldSeconds": 5,        // finished loading without proof of Kiln: how long it waits to be judged (1..20)
  "definitionsWaitSeconds": 5,    // Kiln-only entities wait this long for a Kiln client's content answer (1..30);
                                  // 120 s, fixed, for one that answered "deferred" (its world doesn't run yet)
  "maxMessageBytes": 262144,
  "messagesPerSecond": 200,
  "bytesPerSecond": 524288,
  "floodKickDrops": 2000,
  "labPort": 0,               // LAB ONLY: UDP 127.0.0.1:<port> for tools/nettest's fake clients
  "receiveBudget": true,      // dedicated server: end the game's receive step after 512 packets or 25 ms (below)
  "receiveStore": true,       // a player's game: 8 MiB for received messages instead of the game's 1 MiB (below)
  "serverId": null,           // default: kiln/data/kiln-network/server-id (generated once, "srv-" + 12 hex)
  "serverName": null,         // default: enshrouded_server.json name
  "modpack": null,            // {url, sha256, name?, version?, size?}: where players get the mods (launcher publish)
  "advertise": true           // send server id/name, modpack and required mods in REJECT/WELCOME
}
```
The file is `network.json` in the config folder (`KilnPaths.Config`: `kiln/config`, or the active profile's
configDir on a client). `Network.ReloadConfig()` re-reads it (admin op `network_reload` does that and rehashes).

## The store for received messages on a player's game
Since 0.2.0-dev.33.35 (docs/re/network.md "The store for received messages"; not yet seen in a real game):
- The game keeps messages it received and has not read yet in **1 MiB** on a player's game (a dedicated server: 50 MiB)
  and reads them on its main thread. When a join keeps that thread busy for a few seconds the server's first messages
  fill it, and the game drops the rest until it reads again (`[session] Drop received message! Out of Memory`).
- kiln.net makes it **8 MiB** (sigdb feature `net.receive_store`), when it finds exactly the game's 1 MiB. Another size,
  set by somebody else, stays. It is 7 MiB more of the game's 210 MiB permanent heap. By players' logs 6 to 9 MiB of that
  heap stay free with it; where less than 4 MiB would, the store stays 1 MiB. kiln.log says once which it was.
- In a world of your own the same store holds what the players who joined you send. Your own game's messages to that world
  don't go through it.
- `"receiveStore": false` in network.json (or `KILN_NET_RECEIVE_STORE=0`) leaves the game's 1 MiB; read when kiln.net
  loads.
- When the game refuses a message all the same, kiln.log warns once per world, with how long the game's main thread had
  stood still and the longest Kiln step in that time (which need not be the cause): `net: the game refused messages: its
  store for received messages (8 MiB) was full. ...`. Past about 2 s of waiting the game's own limits (4,096 messages per
  channel, 64 ticks of world updates) still drop world updates.

## The game's session watch and the receive budget
Since 0.2.0-dev.32.9, on a dedicated server (docs/re/network.md "The receive livelock"):
- **The receive budget** (sigdb feature `net.receive_budget`). The game's session thread takes every received packet
  before it sends anything, with no bound: when packets come in at least as fast as it handles them it never sends
  again (no acks, no world, no kicks), the clients resend, its packet pool (2048 packets) fills and stays full, and
  every player freezes until a restart. kiln.net ends a call of that receive step after 512 packets, or after 25 ms once
  it handled 64, at the top of a turn and along the loop's own exit; the next call goes on where it stopped. A normal
  call handles a few packets and never meets either bound. `"receiveBudget": false` in network.json (or the environment's
  `KILN_NET_RECEIVE_BUDGET=0`) leaves the game's step as it is; read when kiln.net loads (restart to change it).
  - It frees the loop, not the pool: it lets the session send while the pool still has free packets, which keeps the
    clients from resending it full. Once the pool is full, the game's receive thread takes back every packet the loop
    frees before the session sends, so those sends fail as before and the watch below says to restart.
  - Only on the server builds it was measured on (its sigdb qualification, `qualified/net.receive_budget`). It changes
    the game's control flow on its network thread, so on a new game build kiln.log says `receive budget off: not
    measured on this game build` and the game's own step runs until Kiln re-reads the loop on that build.
- **The watch** (sigdb feature `net.packet_pool`): the packet pool read once per server frame, the game's own trouble
  lines counted from its log, and kiln.log lines when the session looks stuck (the pool at 98% or more for 3 s, or 100
  "acknowledge not stored" lines in 10 s): `net: the game's network session looks stuck (the receive livelock): ...`,
  a reminder each minute, and `net: the game's network session sends again after N s stuck` at its end. The numbers
  go into the `net` section of tick-stats.jsonl ([architecture.md](architecture.md)).
- kiln.log says what is on at boot: `net: session watch: packet pool reading on, receive budget on (...), tick-stats
  "net" section on`.

## Server modpacks
A server tells joining players what they need and where to get it; the launcher turns that into a consent modal
(docs/kiln/launcher/modpacks.md). Nothing here downloads anything.

**What players need** (`Network.Advertised.Required`): every loaded, temporarily fault-disabled, or server-skipped client-side mod in `Mods.All` with a folder whose manifest says
`clients: "mod"` (default from `side`: `server` -> none, `both` -> mod; a `side: client` mod only when it states `clients: "mod"`
itself, since 0.2.0-dev.33.17: it changes its own player's game only), not switched off with `.disabled`, not failed, unloaded, pending, or skipped for profile/package reasons (transient faults keep stable vanilla-client protection and modpack advertisement intact while the handshake's stated-mod check follows loaded mods only); plus
`kiln/native/<id>/native.json` folders with `clients: "mod"` (default from side: client -> mod). Each one with the kdh1
of its folder (`DirHash`, the C# port of `schema/fixtures/dirhash/dirhash.py`; NFC through the OS's
`NormalizeString` because the host runs with invariant globalization). A Kiln mod is advertised by its identity
(`DirHash.ModIdentity`, launcher/contracts.md 5.11): its kdh1 without what a cook left in `assets/cooked`, so a mod
cooked on the server (no models, a report that names the server's files) has the hash of the same mod cooked in a
player's game. Hashes are computed on the thread pool, cached
by each folder's tree signature, refreshed when the mod list changes and every 60 s; `Pending` until the first pass.
The launcher's `kiln_manage::modpack::required` computes the same list offline (lab parity test).

**Handshake properties** (both REJECT and WELCOME, when `advertise` is on; values are text):

| Key | Value |
|---|---|
| `kiln.server.id`, `kiln.server.name`, `kiln.server.kiln` | the server's id, name and Kiln version |
| `kiln.modpack.url`, `.sha256`, `.name`, `.version`, `.size` | network.json `modpack` |
| `kiln.required`, `kiln.required.1`, `kiln.required.2` ... | JSON arrays of `{id, version, hash, kind?}` (`kind` omitted for kiln), each chunk <= 4000 bytes |
| `kiln.required.count` | how many mods players need in total |
| `kiln.required.more` | how many did not fit (only when truncated) |
| `kiln.required.pending` | `"1"` while the hashes are not computed yet |

The chunks are cut so the whole frame stays <= 7 KB (kiln.net's frame is 8000 bytes; WELCOME is not fragmented):
about 50 mods fit, the rest are counted in `kiln.required.more`. Every value stays within the 0.1 decoder's limits
(key <= 128 bytes, value <= 4096 bytes, <= 256 properties), so old clients decode the frames unchanged.

**Client side** (`Network.ServerAdvert`): the server's properties parsed back. On every REJECT, on the first WELCOME
of a connection and when a server never answers, Kiln.Network writes `kiln/state/last-server.json`
(`schema/state-last-server.schema.json`): outcome (`rejected` | `welcome` | `vanilla`: no Kiln, or a WELCOME without
`kiln.server.*`), reason, server `{id, name, address: null, kiln}`, modpack, required[], truncated, missing[],
switchedOff[], and the previous entries as history (newest first, at most 20). Written on the thread pool, atomically (tmp + rename).
- `missing[]` on a refusal: the mods the REJECT's details name (`<id> <version> (missing)`, `<id> (missing)`, or `(client has …)`), which
  is what the server refused for. Under the default policy that's only mods that state `clients: "mod"`; required[]
  can hold more (a `side: both` mod whose `clients` only defaults to `"mod"` is in the modpack, but no reason to refuse).
  A REJECT without details falls back to the rule below.
- Since 0.2.0-dev.33.41, `switchedOff[]` lists the shared mods the server named that the fault policy disabled in this
  game and whose version matches (or the server gave no version). A different version stays in `missing[]`.
  For a disabled mod the file's `reason` gives the local advice or the version difference. If only a restart is needed,
  `missing[]` is empty and `modpack` is null so even older launchers skip the offer. The wire REJECT stays unchanged.
- `missing[]` otherwise: required ids this client lacks, has switched off or has with another hash, from its loaded
  mods, `state/native.json` and the other engines' mods in its game folder (the folders and ids the server reads its own
  from: ShroudForge, Flame, Green Eye, SET ...). Each kind is compared by the hash the server advertises: a Kiln mod by
  its identity (its cook outputs, `assets/cooked`, do not count, on either side), another engine's mod by what stays the
  same while it runs (the Library entry of Kiln's copy, else its files without logs and settings). Only a mod that runs
  in this game counts, as the server needs it running: a ShroudForge copy switched off (`enabled: false` in its
  `extended.mod.json`, which Kiln writes for a mod switched off in the profile) or whose `targets` leave out `client`
  is missing, as a Kiln mod switched off in the profile is. Not yet matched: mods a Kiln client runs from the Library
  rather than an engine folder (EML mods, EMF's DLL mods and Shroudtopia mods without that engine's own loader), so
  they are still listed. Up to 0.2.0-dev.31.17 only Kiln and native mods were looked at, so every other engine's mod
  was listed.
- `hosted: true`, `missing[]` empty: the server is this game's own world (the server role runs in this process and
  advertised this game's server id). kiln.log says `welcome from your hosted world (<id>, this game)`; another server
  is `server <id> "<name>"`. The launcher offers no modpack for it. `hosted: false` is final, also for a server that
  advertises this game's id while no world runs here (a copied `serverId`). Only an older file without `hosted` makes
  the launcher compare the server id with the game folder's own (network.json `serverId` or
  `kiln/data/kiln-network/server-id`).

## Wire format (one kiln.net frame each)
`'K' 'N' 0x01 type`, then:

| Type | Payload |
|---|---|
| 1 HELLO | u16 protocol, str kilnVersion, u32 nonce, mods `[str id, str version, u8 side]`, channels `[u16 0, str name, str version, bool required]`, properties `[str, str]` |
| 2 WELCOME | u16 protocol, str kilnVersion, u32 nonce, str policy, u32 maxMessage, mods, channels `[u16 id, …]`, warnings `[str]`, properties |
| 3 REJECT | str reason, details `[str]`, then (Kiln 0.2+, optional) properties `[str, str]` |
| 4 DATA | u16 channel, u16 message, body |
| 5 FRAGMENT | u16 channel, u32 seq, u16 index, u16 count, (index 0: u16 message, u32 total), chunk |
| 6 PING / 7 PONG | u32 nonce, u64 sender ms |
| 8 BYE | str reason |
| 9 CHANNELS | channels `[u16 id, str name, str version, bool required]` |
| 11 OFFER | u8 what (1 HELLO, 2 WELCOME, 9 CHANNELS), u32 id, u32 length, u8 flags (1: the shortened frame follows) |
| 12 PULL | u8 what, u32 id, u32 offset (= length: all of it is in) |
| 13 PART | u8 what, u32 id, u32 offset, u16 count, `count` bytes of the whole frame |

Lists are a varint count, strings are a varint byte length plus UTF-8, and integers are little-endian.

## Lab tests (no client needed)
```sh
echo '{ "labPort": 25881 }' > ~/srv/enshrouded/labs/<lab>/kiln/config/network.json
KILN_OUT=… tools/deploy-server.sh ~/srv/enshrouded/labs/<lab> --policy any --samples   # with mods/tests/net-test built into $KILN_OUT/mods/net-test
tools/lab/lab.sh start <lab>
tools/nettest/nettest.py --port 25881 --lab ~/srv/enshrouded/labs/<lab>
```
Each UDP source address is one fake client (peer `0x8000000n`, "lab-n"). A lab peer may stand in for a player's Kiln game
(`Network.LabStandIn(peer, player)`, lab-only `KILNX001`, since 0.2.0-dev.32): `PeerOf(player)` is then that lab peer, the
server's messages to the player go to it and its messages are the player's (`NetContext.Player`), until it stops or
leaves, or the player's own connection ends (the next player who joins gets that entity id); only one at a time per
player. Lab scripts use it for a bot player's game (tools/lab/README.md, "Bot players").
The suite covers:
- handshake and re-handshake;
- echo (200 messages, in order);
- JSON;
- fragments both ways, up to 250 KB;
- oversize and over-limit messages;
- 62 malformed frames;
- broadcast to 2 clients;
- channel version mismatch;
- ping both ways;
- the rate limit and recovery;
- policy refuse/warn/versionMatch/protocol;
- hot reload of the test mod while clients are connected (channel table update, then a leak-free `reload-test`);
- NetSample's ping and announce;
- clients without Kiln (`vanilla`, needs `--lab`), with simulated peers: no wait when nothing is at stake; hold, REJECT and kick at the
  deadline; proof first; late proof; HELLO without proof; kiln.net's own time limit; let in;
- the admission controller (`admission`, needs `--lab`; net-test registers one requirement of each kind through its
  `gate-admit-*` controls): a join hold puts the gate in "hold all"; a proved client is held by that holder and keeps its
  frames both ways (a Welcome, a message and its answer); a second holder keeps it held; its end lets it in within a step;
  a deadline refuses it with the holder's reason and it is never let in; an OnJoin decider holds a joining client; a
  mandatory protocol refuses a client without the channel in its hello, and a client without Kiln is held, then refused;
  a client without Kiln let in under `modSync: off` has `FramesOut` 0;
- a refused peer the login error cannot reach (`admission_fallback`, needs `--lab`; net-test's `gate-admit-kickfail` sets
  kiln.net's lab switch): the game's session kick runs on the server's own machine index and the session refuses it in
  the game's log (the host, then a handle no machine has); with the login failure failing, a refused Kiln client and a
  refused client without Kiln are ended by the session kick and never let in (lab peers have no game connection: theirs
  is being forgotten); with the session kick failing too, both stay blocked, flagged, named on the Network page, logged
  once, and never let in, also after Kiln.Network stops holding the gate for them;
- what is withheld (`withheld`, add `--game-templates <n>` from a lab without mods): every template in the world against what
  kiln.assets reports, a real entity of each Kiln-only template, their children, a template resource added and removed at run time;
- the client guard and the held-back resend (part of `withheld`), on the game's own create reader and relevance step, which the server exe
  has too; a free player slot is used;
- kiln.content's added-buff check at the join (`content_join`, needs `--lab` and a buff room that holds records: a server
  with mods/tests/statusblock-join-test, or its placeholders after it was removed): a client whose HELLO has
  `kiln.content.held-answer` is held by kiln.content, gets the content state while held and is let in by its deferral
  (ack 4); an older client is not held, and its `program_refresh` WRONG_THREAD error is taken as applied; a refusal while
  held refuses it with its reason; silence refuses it at the 25 s deadline with the timeout text (docs/kiln/sync.md);
- the wait for definitions (`definitions`, needs Kiln-only templates): released by an ack of the state it was sent, not by an ack of
  another state, by its deadline, no wait without the channel;
- a template added during play (`hotload`, needs `kiln/staged/creaturetweaks`): CreatureTweaks loaded while three fake clients are
  in, each standing for the player of a free slot, and an Elite Vukah spawned in the step its template appears. On each slot, the
  game's relevance step shows the elite kept back while a game entity and an entity of a known Kiln template go in. An ack of the
  old state keeps it back, and the ack of the state that defines it sends it. A client without the content channel gets it
  within a second. One that never acks gets it at the deadline. The server's log order is checked: registered, spawned, kept
  back, state sent, acked, cleared;
- server modpack properties (`advert`): WELCOME/REJECT props, the 0.1 REJECT decoder on new frames, the advertised
  hash (a Kiln mod's identity) against the Python reference over the lab's mod folders, the dirhash fixtures hashed by
  the C# port under Wine (controls `dirhash` and `modhash`: kdh1 and a mod's identity), modpack in network.json,
  `advertise: false`.

The net-test mod also checks at load (`advert.*`, `lastserver.history` PASS lines in kiln.log): REJECT with properties
through the 0.1 decoder, zero padding, a 300-mod required list truncated under 7 KB, and the last-server.json history.

Last run (svn 1287369): `nettest: 111 PASS, 0 FAIL` with net-test and NetSample. With npcsample and quests-sample too
(`modSync: warn`): `handshake,policy,missing_mod,vanilla,withheld,definitions,hotload` gave 101 PASS, 0 FAIL.

With the real client (Kiln on both sides): handshake in a hosted world and on the lab server, NetSample ping/pong (26-29 ms),
the refuse path for a Kiln client that lacks a required mod (toast + login failure, rejoin afterwards), and the Kiln menu's Network tab (server mods, clients,
round trip). Details: `docs/re/network.md` "Runtime". Server modpacks with the real client: the refusal
carried the server's properties into `last-server.json`, and after the launcher installed the modpack the rejoin got
WELCOME (docs/kiln/launcher/modpacks.md "Checks done").
