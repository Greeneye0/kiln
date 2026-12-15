# A market built from five independent mods

Use this example with the private library fixture host. The exact API `=0.2.63-libraries.1` is a test target. No released Kiln accepts it. Keep these files out of your game and production server.

[Market](Market/MarketMod.cs) owns a pricing API. The other four projects compile from [the public reference](contracts/market.contract.json). Each project has its own manifest, assembly and package. No consumer references Market.dll.

| Package | What happens on a server tick |
| --- | --- |
| [Shop](Shop/ShopMod.cs) | Binds `Market.Api.Quote` once during setup and requests a quote for 100 units of `market:gold`. |
| [Loyalty](Loyalty/LoyaltyMod.cs) | Reduces 100 to 90 at priority 10. |
| [Guild](Guild/GuildMod.cs) | Requests priority 0 **after Loyalty**. That constraint puts it second. Reduces 90 to 85 and observes the final result. |
| [Ledger](Ledger/LedgerMod.cs) | Observes the same final price. Keeps its own tick when Market is absent. |

The test starts with no world. Shop cannot get a price then. On the first eligible tick the log contains `Shop quote = 85 gold`, `Guild saw 85 gold` and `Ledger saw 85 gold`. The quote never spends money. Try removing Guild to get 90. Removing Market disables its required consumers. Ledger still prints `Ledger tick active` and explains why its price feature is unavailable.

Use `kiln library status path/to/state/mods.json` to inspect the last host report. The discount order shows the requested priorities and the effective positions. A static `library validate` describes the package graph only. See the [ordered report fixture](../../../schema/fixtures/libraries/state/ordered.json).

## Try the packages offline

From a source checkout with the .NET 10 SDK, pack into a new absolute directory. The script builds the consumers first, generates provider contracts and pages, compares the two contract pins and records the archive checksums.

```sh
bash mods/samples/Community/pack.sh "$PWD/community-output"
```

For the full offline example use a fresh path with the [installation fixture](../../../managed/tests/LibraryFixtures/library-install.sh). It also requires Cargo. It builds the matching trusted image checker and CLI in disposable locations, tests a coherent manifest edit against stale assemblies, places the five approved packages in a simulated profile and exercises the exact files in two orders. The script never starts a game.

```sh
bash managed/tests/LibraryFixtures/library-install.sh "$PWD/community-checked"
```

This repository's shared wave runners wrap these scripts with `tools/run exec`. Use `--need dotnet` plus `--need cargo` for the second script and a fresh output path under the runner's `KILN_OUT`.

## Extend it

- [Travel](Travel/TravelMod.cs) demonstrates a decision with all-pass and fault defaults. The provider still checks its own mandatory rule.
- [MarketPrices](MarketPrices/) and [Rates](Rates/) show a quote that depends on an applied declared number.
- [Observations](Observations/README.md) shows advanced providers sharing a controlled function and an ordinary consumer of a typed result.
- [Companions](Companions/README.md) uses separate server and client packages for a private transport fixture.

Read [Writing a community library](../../../docs/kiln/modding/community-libraries.md) for grants, requirements, the SDK outputs and how to compare changes.
