# A market built from five independent mods

For the installed C# binding, start with [Local's projects, locks and field-test checklist](Local/README.md). The projects directly in this directory use `=0.2.63-libraries.1` to exercise a separate test host. The two sets share source code. Use the local projects to get the correct assembly metadata and manifest for the installed API.

[Market](Market/MarketMod.cs) owns a pricing API. The other four projects compile from [the public reference](contracts/market.contract.json). Each project has its own manifest, assembly and package. No consumer references Market.dll.

| Package | What happens on a server tick |
| --- | --- |
| [Shop](Shop/ShopMod.cs) | Binds `Market.Api.Quote` once during setup and requests a quote for 100 units of `market:gold`. |
| [Loyalty](Loyalty/LoyaltyMod.cs) | Reduces 100 to 90 at priority 10. |
| [Guild](Guild/GuildMod.cs) | Requests priority 0 **after Loyalty**. That constraint puts it second. Reduces 90 to 85 and observes the final result. |
| [Ledger](Ledger/LedgerMod.cs) | Observes the same final price. Keeps its own tick when Market is absent. |

The test starts with no world. Shop cannot get a price then. On the first eligible tick the log contains `Shop quote = 85 gold`, `Guild saw 85 gold` and `Ledger saw 85 gold`. The quote never spends money. Try removing Guild to get 90. Starting without Market leaves its required consumers blocked. Ledger still prints `Ledger tick active` and explains why its price feature is unavailable. During a session, unload required consumers before unloading Market.

Use `kiln library status path/to/state/mods.json` to inspect the last host report. The discount order shows the requested priorities and the effective positions. A static `library validate` describes the package graph only. See the [ordered report fixture](../../../schema/fixtures/libraries/state/ordered.json).

## Listen to the first quote

Add [FirstQuote](FirstQuote/FirstQuoteMod.cs) to the five projects above. It imports
only [the final notice](FirstQuote/kiln.mod.json). It logs `First quote = 85 gold`
and disposes its subscription inside the callback. Guild and Ledger still receive
each later quote. Loading a fresh FirstQuote instance gives it one new subscription.

The [managed package test](../../../managed/tests/Kiln.Host.Tests/LibraryFirstQuoteTests.cs)
exercises the folder and archive forms in a disposable host. It checks the listener
counts directly because Guild and Ledger skip duplicate log lines. This additional
project is independent of the five-package installation example.

To see the difference in your logs, follow
[the TestKit example](../../../managed/tests/Kiln.TestKit.Tests/CommunityLibraryTests.cs)
with separate archives. Start with Market, Shop, Ledger and FirstQuote.
Give the harness a few steps after each change.

| Change | Ledger's next logged price | FirstQuote's next log |
| --- | --- | --- |
| Start | 100 gold | 100 gold |
| Load Guild | 95 gold | None |
| Load Loyalty | 85 gold | None |
| Reload FirstQuote | No change | 85 gold |
| Unload Guild | 90 gold | None |
| Unload Loyalty | 100 gold | None |
| Reload Market and its consumers | 100 gold | 100 gold |

Guild loads first in this sequence. Once both modifiers are present, its
`After` rule puts Loyalty first. Ledger keeps listening across those price
changes. Reloading FirstQuote creates a fresh instance and one new listener.

## Deliver a reminder on the next tick

[QuoteReminder](QuoteReminder/QuoteReminderMod.cs) imports the same
[`market:api.quoted` notice](QuoteReminder/kiln.mod.json) and uses
`Context.Libraries.Post` to log the price one tick later. It keeps the
subscription until that callback runs. Disposing it cancels any later
reminders already queued for this instance.

Try the [TestKit cases](../../../managed/tests/Kiln.TestKit.Tests/CommunityLibraryTests.cs)
with Market, Shop, Ledger and QuoteReminder. Wait for `Queued quote of 100 gold`.
Add Guild before the next step. Ledger sees 95 gold. What QuoteReminder logs
depends on which packages you kept between steps.

| Change before adding Guild | Next tick | Tick after that |
| --- | --- | --- |
| Keep all three participants | Reminder = 100 gold | No further reminder |
| Reload Shop, Market or QuoteReminder | No reminder | Reminder = 95 gold |
| Unload QuoteReminder | No reminder | No reminder |

The tests build QuoteReminder separately from the five pricing archives
and run each case in a dedicated and a hosted TestKit world.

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

## Check a provider in CI

Save the previous public contract separately. Run [check-contract.sh](check-contract.sh) with a trusted local CLI, that saved JSON, your SDK project and a new output directory. For example, in a checkout with the local CLI path in `KILN_CLI` run the following.

```sh
bash mods/samples/Community/check-contract.sh "$KILN_CLI" \
    mods/samples/Community/contracts/market.contract.json \
    mods/samples/Community/Market/Market.csproj "$PWD/market-review"
```

The script packs the project, extracts the exact public projection and compares it with the baseline. Keep `identity.json`, `current.contract.json` and `changes.json` as build artifacts even on failure. A changed shape or removed member fails the job. Review added operations, changed member versions and the actual provider behavior separately. A passing comparison cannot certify the current game, data or client.

[The source-tree rehearsal](../../../managed/tests/LibraryFixtures/author-ci.sh) builds the CLI and runs all three cases offline. Market 2.3.1 matches the pin. Market 2.4.0 adds an operation and changes a member version. Market 2.4.1 changes quote units, which must fail. In a shared wave, run this script through `tools/run exec` with both the Cargo and .NET requirements.

## New money from a data pack

[Mint](Mint/README.md) converts a [JSON currency](Amber/registries/currencies.json)
to gold, then calls the same Market API. Mint Shop asks for 30 coins. Loyalty and
Guild reduce the converted 120 gold to 103. Changing the data source closes that
quote while the ordinary Shop can still get its 85 gold estimate.

## A ferry with independent boarding rules

[Travel](Travel/TravelMod.cs) owns the [boarding and arrival contract](../../../docs/kiln/modding/libraries/travel.api.md).
The same packing script builds [Dungeon](Dungeon/DungeonMod.cs) and [Timetable](Timetable/TimetableMod.cs)
from the pinned JSON before it builds Travel. These packages have no dependency on Market.

* Timetable binds two read-only calls. `Travel.Api.CanBoard` asks about one passenger.
  `Travel.Api.MountPrerequisites` reports the individual root attachment and ground control capabilities.
  Neither query starts a trip. Even two positive capability answers cannot authorize a ride.
* Travel simulates three passengers once per fixture world. Dungeon passes on the sailor, denies
  the delver and votes to allow the guest. The operator still refuses guests. Remove Dungeon
  to see the all-pass default admit the delver.
* On the next turn Timetable logs `Ferry arrived at travel:harbor`. It receives no arrival for
  denied trips or a trip abandoned on world change. Without Dungeon it also logs the cavern arrival.
* [FerryBoard](FerryBoard/FerryBoardMod.cs) is an optional client overlay for a locally hosted session.
  Timetable passes the completed destination to it through Kiln's existing same-process inbox.
  The overlay accepts two known labels from Timetable and queues a success toast. A dedicated
  server needs no UI assembly or remote client. No transport to a joined client is declared.

The [host tests](../../../managed/tests/Kiln.Host.Tests/LibraryTravelTests.cs) run with both mount
capabilities absent. The hosted fixture checks toast submission only. It has no game renderer.

## Extend it

- [MarketPrices](MarketPrices/) and [Rates](Rates/) show a quote that depends on an applied declared number.
- [Camp Lights](CampLights/README.md) uses [Wick](Wick/WickMod.cs) to estimate how long an applied lantern would burn.
- [Observations](Observations/README.md) shows advanced providers sharing a controlled function and an ordinary consumer of a typed result.
- [Companions](Companions/README.md) uses separate server and client packages for a private transport fixture.

Read [Writing a community library](../../../docs/kiln/modding/community-libraries.md) for grants, requirements, the SDK outputs and how to compare changes.
