# The mod API: network and client

Part of the mod API guides ([api.md](api.md) is the index). Here: Kiln network channels, Steam messages, and the client
(state, `BuildingInput`, `SteamGuard`). Signatures are the common ones; the XML docs and the generated API reference
([docs-map.md](docs-map.md)) have the rest.

## Network
```csharp
var ch = Network.Channel("mymod:main", version: "1")
    .Register<Ping>((m, ctx) => ctx.Reply(new Pong(...)), NetDirection.ToServer)
    .Register<Pong>((m, ctx) => Hud.Toast("pong"), NetDirection.ToClient);
ch.SendToServer(new Ping(...)); ch.SendTo(player, msg); ch.SendToAll(msg);
```
Register messages in the same order on both sides. A binary body of your own (`OnRaw`, `INetMessage<T>`, a codec) can
end in up to 3 zero bytes of padding (never on the lab transport): allow exactly those (`docs/kiln/network.md` "Padding").
Server handlers on the tick thread, client handlers on the main
thread. Content changes reach Kiln clients without any code (content sync); configs need `[Synced]`, or the server owner's
locked settings (dev.32.37+, any entry of any config: docs/kiln/server-locked-settings.md).
dev.28+: `NetPeer.FramesIn` / `FramesOut` count Kiln-channel frames per player. A refused player whose refusal fails is
kicked (`net.disconnect`). dev.29+: the join compares each `side: both` boot mod's committed content
(`docs/kiln/network.md`).
dev.30.3+ (mod API 0.2.13): `SteamMessages` (Kiln.Network, any thread, never waits): a mod's own Steam peer-to-peer
messages, outside the game's connection. `SteamMessages.Open(first, last, answerSessions)` → `SteamLeaseResult`
(`Lease`: a `SteamMessageLease` on Steam channels `first..last`, 0..65535, no overlap, at most 16 in the process; closed
at `Dispose()` or the mod's unload). `lease.Send(steamId, channel, data, SteamSendFlags.Reliable)` (≤ 524,288 bytes;
`SteamResult` = Steam's EResult), `lease.Receive(channel, buffer)` (one message or `NoMessage`; too big for the buffer:
taken and `Dropped`), `lease.Accept(steamId)`, `lease.SetAcceptPolicy(SteamAcceptMode.None | Any | Listed, ids)` (the
session lease only, ≤ 256 ids; `Any`/`Listed` need Steam ready), `SteamMessages.Status` (never throws), `Available`.
Results carry `Refusal` (`SteamMessagesRefusal`: `NotPermitted`, `Taken`, `SteamNotReady`, `LeaseClosed`,
`ClosedForExit`, `SteamRefused`, `Dropped`, `NoMessage`, `Fault`). Capability `net.steam_messages` (`pending` until
Steam is ready; `Open` works then). **A mod opts in with `"steamMessages": true` in its kiln.mod.json
(`ModInfo.SteamMessages`); without it `Open` throws `InvalidOperationException`. A lease is the mod's own: kiln.net
checks the mod's owner on every lease call and closes its leases when it unloads.** Prefer Kiln channels. Check `SteamMessages.Available` before sending and treat every message as untrusted. Page:
`docs/kiln/services/net-steam-messages.md`; wiki `steam-messages`.
Since 1.0, `lease.AcceptMode` and `lease.AcceptedIds` read the policy back (the mode and `Listed` ids kiln.net kept;
`None` and empty before any, without `answerSessions`, or once closed).
Entity holds (`NetEntityHolds`, server, tick thread; `docs/kiln/network.md` "Entity holds"): `Hold(entity, seenBy)` keeps
an entity out of every game but the host's and `seenBy`'s, `Release`, `IsHeld`; since 1.0 `HoldOf(entity)` reads this
mod's own hold back (its players in id order; null: it holds none).
Item remap (`Replication`, server, tick thread; `docs/kiln/services/replication.md`): `RemapItems(PeerSelector)` hides
Kiln-only items from more peers; since 1.0 `Remaps()` lists the calling mod's selectors still in force, in call order.

## Client
`Client.State` (`Menu`, `DedicatedServer`, `Hosting`, `Remote`), `Client.IsClient`, `IsHosting`, `LocalPlayer`,
`Client.Tick += (in TickInfo t) => ...`, `Client.Post(action)`, `await Client.NextTick()`.
dev.26+, experimental (`KILNX002`), never run in a real client: `SteamGuard` (Kiln.Client, client only, any thread) stops
the game client reporting achievements to Steam. `SteamGuard.Hold(reason)` (an `IDisposable`; throws
`KilnUnavailableException` when it cannot protect), `TryHold(reason, out hold)`, `Latch(reason)` (until the game exits),
`Status` (`SteamGuardStatus`), `Protecting`. Call `Hold`/`TryHold`/`Latch` on the game's tick thread. Not covered: the game's
own stat reset, other mods' Steam calls, a player without Kiln.
dev.30.3+ (mod API 0.2.13): `BuildingInput` (Kiln.Client, client only, any thread, never waits): the local player's
ordinary building input, as if the player pressed it; the server still checks permissions, resources, range and
placement. `BuildingInput.Select(item, slot, material)`, `Place(position, rotation, scale)`, `Remove(...)`, `Undo()`,
`Dismantle(prop, position, rotation, scale)` (each with `expectedSession = 0`, or `Client.ClientWorldSession`) →
`BuildingInputResult` (`Ok` = queued, never "built"; `Refusal`: `Busy`, `Stale`, `NoLocalPlayer`, `ModUnloaded`,
`Rejected`; `Request`). `BuildingInputRequest.State` (`Queued`, `Pressed`, `Dispatched` = sent as input, not the
server's answer, `TimedOut` after 5 s, `Cancelled`, `Unknown` = not your latest), `Cancel()`. One request slot for the
whole client. Bad arguments throw `ArgumentException` (scale each in (0, 1024], a finite non-zero rotation).
`BuildingInput.Available` (capability `client.building_input`) says whether this game build has the input path; Kiln hooks it
at the first request. Ask first: when the row is off, calls throw `KilnUnavailableException` with the reason. Since 0.2.0-dev.32.2 the player's own crosshair no longer refuses a mod's placement
(Kiln clears the four verdict bits the server took from it; sigdb `client.cursor_verdict`): the server still checks
occupancy, reach and the rest, but the surface normal is the mod's to check (`Crosshair.TryGet`'s `Normal`, or
`Queries.GroundBelow` around the spot). **Not checked in a real game yet.** Native: kiln.client `building_input_submit`,
`_status`, `_cancel` and `KilnBuildingInput` are in the SDK's `kiln_client.h` (table 80 bytes; check `header.size`). Page:
`docs/kiln/services/client-building-input.md`; wiki `building-input`.
0.2.0-dev.32.12+: `Client.CopyToClipboard(text)` (Kiln.Client, game client only, any thread, returns at once) puts text
on the player's system clipboard → `ClipboardResult` (`Copied`; `Refused`: empty, over `Client.ClipboardMaxBytes` (4096
UTF-8 bytes), a control character but tab/LF/CR, a lone surrogate, or the game window has no focus; `Busy`: another program
holds the clipboard, try later; `Unavailable`: a dedicated server). A null text throws. `Client.ClipboardAvailable`
(capability `client.clipboard`). Copy in answer to the player (a key, a click, a menu entry). Page: `docs/kiln/client.md`
"The clipboard".
