# A server library with a separate client companion

Orchard owns the price of apples. A player installs Stall and its local dependency Signs. The server implementation stays on the server. In a hosted game the combined installation still runs the authority on the server tick.

| Package | Responsibility | Local contract |
| --- | --- | --- |
| [Orchard](Orchard/OrchardMod.cs) 2.0.0 | Validate a quantity of 1 to 100 and quote three gold per apple | `orchard:api.quote` 1.0.0 |
| [Stall](Stall/StallMod.cs) 1.1.2 | Ask Signs to format the amount, then add the unit | `stall:api.display` 1.1.0 |
| [Signs](Signs/SignsMod.cs) 1.0.0 | Format an integer with invariant culture | `signs:api.amount` 1.0.0 |

The [server manifest](../../../../schema/fixtures/libraries/peers/orchard.json) keeps `clients` at `none`. Its independent `libraries.peers` entry requires Stall's display contract and `orchard:stall.prices` wire version 1. The [Stall manifest](../../../../schema/fixtures/libraries/peers/stall.json) declares support for that protocol. Stall binds the local Signs contract through the normal package dependency and a checked-in [consumer reference](../contracts/signs.contract.json). Supplying both sides of one package would still require matching bytes on both. Stall and Signs state `"clients": "mod"`: since 0.2.0-dev.33.17 a `side: client` mod is one players need only when it says so, and only then do a server's folder export and player pack carry it.

## Inspect an offer offline

After packing these projects separately, pass the resulting paths explicitly.

```sh
kiln library offer --server orchard-2.0.0.kiln \
    --client stall-1.1.2.kiln --client signs-1.0.0.kiln
```

The offer fixes the server revision and the complete client selection. If Signs is missing, select Signs 1.x matching Stall's dependency. If another Stall version replaced the file, regenerate and review the offer. Reusing the previous hash cannot authorize different bytes. The command reads files locally. It neither installs nor shares an offer.

## What the controlled test demonstrates

[The route test](../../../../managed/tests/LibraryFixtures/companion-routes.sh) packs all three projects. It exercises the folder and Crucible player-pack builders with temporary directories, installs both client sets and checks the running code against the original selection. The [explicit adapter](../../../../managed/tests/Kiln.Network.Tests/LibraryCompanionRoutes.cs) handles one quantity and one reply, each an unsigned 32-bit little-endian value. Seven apples produce 21 on the authority. Only the joined client's own tick may ask Stall to display `21 gold`. A second field proposing a price makes a request invalid.

A declared peer requirement never publishes arbitrary methods to a network. This adapter is confined to the controlled test host. Normal offers requiring it are refused. No live server, client, replicated item, payment or public network binding is qualified by these examples.
