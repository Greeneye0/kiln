# Community library source examples

These projects target `Kiln.Sdk/KILN_SDK_VERSION`. Use .NET 10 and put the matching MDK packages in a folder named `sdk` beside the extracted `examples` folder. The included NuGet configuration reads only that local feed. If your MDK is elsewhere, change the `kiln-local` path. Start a terminal inside `examples`.

## What is Orchard?

Orchard is an example library. Its fictional harvest returns two fruit per tree. You can see the
entire interaction in the log without changing a save or finding a tree in the game.

Build the `orchard` group below. Harvester calls the function with 10 trees. Fertilizer adds two
and FrostGuard cancels the request at 12, so Tally observes zero fruit. Disable FrostGuard and
restart. CiderPress now doubles the 12 trees before calling the original, producing 48 fruit.
Look up `orchard:api.harvest` in Kiln's Game Functions registry to see the active hooks.

This example uses a C# implementation. For an existing game action, the provider author supplies
a game mapping and connects it to the same contract. The five consumer mods can stay unchanged.

## Try a price quote

Keep `nuget.config` and `Directory.Build.props` at the root of the extracted examples. The projects need the .NET 10 SDK and core targeting pack. On systems that package ASP.NET separately, the shared build settings keep the offline restore from requesting unused web targeting packs.

Build Shop first. It compiles against the pinned contract in `Shop/contracts` without a provider assembly. Then build Market and one discount. Give each build the same fresh, absolute package output directory.

```sh
dotnet build Shop/Shop.csproj -c Release -t:KilnPack -p:KilnPackageOutputPath="$PWD/packages"
dotnet build Market/Market.csproj -c Release -t:KilnPack -p:KilnPackageOutputPath="$PWD/packages"
dotnet build Guild/Guild.csproj -c Release -t:KilnPack -p:KilnPackageOutputPath="$PWD/packages"
```

Read `Market/MarketMod.cs` alongside `Market/kiln.mod.json`. The manifest declares the operation, modifier and notice. The mod defines them during setup. Shop binds to the operation and requests 100 gold during a tick. Guild reduces it to 95. Add Loyalty for a quote of 85 and Ledger to observe the result. No wallet is debited.

For an optional offline review, run the following with Python 3 and the matching Kiln CLI. Use a new workspace. Substitute the profile ID printed by `init` if it differs from `review`.

```sh
python3 -I selection.py packages/libraries.lock.json server Market Shop Guild
kiln library checker --verify-bundle
kiln library init --workspace ./workspace --name review
kiln library install --workspace ./workspace --profile review --lock packages/libraries.lock.json --source market --source shop --source guild
```

Inspect the versions, order and digests. To apply, repeat that last command with `--confirm` and its entire preview token. Verify with `kiln library verify --workspace ./workspace --profile review --mode server`. An offline profile does not launch the game. Changes to the inputs require a fresh review.

## Build a complete group

Run `python3 -I selection.py build quotes ./quote-packages` to build the five pricing projects and their lock. Choose a new directory each time. The script prints the source labels for review. Use that directory's `libraries.lock.json`, pass each printed `--source` and use the indicated mode when verifying. Run `python3 -I selection.py build all ./sets` for nine separate directories. Neither command installs anything.

| Group | Mode | Projects | What to try |
| --- | --- | --- | --- |
| `quotes` | server | Market, Shop, Guild, Loyalty, Ledger | Expect an 85-gold quote and one final notice per observer. |
| `listeners` | hosted | Market, Shop, FirstQuote, QuoteReminder | One listener removes itself and another requests a reminder on the next tick. |
| `travel` | server | Travel, Dungeon, Timetable | Compare a denied trip with an allowed trip. The provider publishes the arrival. |
| `clock` | client | Clockbook, Chime | In a joined client world, read a local clock with no server request. |
| `prices` | server | MarketPrices, Rates, Shop, Guild | In a separate server profile, use the alternative Market provider. Wait for the applied 120% edit and check for a quote of 115. |
| `mint` | server | Amber, Mint, MintShop, Market, Shop, Guild, Loyalty | The script packs Amber's manifest and registry. Once applied, Mint Shop estimates 103 gold. |
| `weather` | server | Skytime, Barometer, Cloudwatch, Weatherlog, Almanac | Wait for `Weatherlog observation Ready` and a completed sample on a verified dedicated server. Cloudwatch logs the first timestamp and Almanac reads the latest. A burst of samples can yield different readings. Missing hook proof makes the observation unavailable. |
| `blocks` | server | Wick, CampLights | Use a matching Kiln client and the Blocks service. Wait for the 30-second estimate. If content changes and the lamp is refused, discard the old estimate and check the reported reason. |
| `orchard` | server | Orchard, Harvester, Fertilizer, FrostGuard, CiderPress, Tally | Requires API `0.2.64`. `Orchard` defines `orchard:api.harvest` and dispatches 3 trees (`Orchard dispatch = 20 fruit` with `Fertilizer` + `CiderPress`). `Harvester` calls it with 10 trees (`Harvester yield = 0 fruit` while `FrostGuard` cancels >= 10 trees; `Tally` still observes `(12, 0)` while `After` hooks skip). Remove `FrostGuard`, `CiderPress` and `Fertilizer` to see Harvester `48 -> 24 -> 20` and Orchard `20 -> 10 -> 6`. |

## Make your own provider

Choose a new package ID and qualify your members with it. Update the project, manifest and generated key references together. Share the `.contract.json` and `.api.md` from the provider's `obj/Release/net10.0` folder. A consumer declares a direct dependency and the members it uses, references that JSON and rebuilds. A changed contract needs a new review. Keep each provider's DLL in its own package.

## Field test and recovery

The CLI workspace and your active launcher profile are separate. With the test process stopped, select a fresh profile on a disposable installation. Add the group's reviewed `.kiln` files together and check IDs, versions and hashes against the lock. If the test installation uses drop-ins, you can instead put the archives directly in `kiln/mods/`. Avoid duplicate IDs in profiles and folders. Keep the source ZIP, checker, contracts and lock outside the mods directory.

1. Use a disposable profile and world. Preserve the original profile, archives and settings. On API `0.2.64` or later, libraries are enabled by default. Only API `0.2.63` needs `mods.community_libraries` set to `true` in `kiln/kiln.json`. Select only the reviewed group and run Doctor. Never combine Market with MarketPrices.
2. Start with Market, Shop and Ledger. Check for no quote at the menu and `Ledger saw 100 gold` in the world. On fresh starts add Guild, add Loyalty, remove Guild and then remove Loyalty. Expect 95, 85, 90 and 100 gold in that order. Remove Market in a copy. Shop should explain its missing dependency while Ledger keeps its own tick.
3. Try each remaining group separately on its intended side. Exit and enter another world with a reminder pending. No previous-world reminder should arrive. Compare the registry and Blocks estimates with their applied inputs. A missing edit or unapplied plan must withhold the result. An unverified observation must give no timestamp.
4. Compare declared integrations with the last start in the launcher. Run `kiln library status path/to/kiln/state/mods.json` on that boot's file. Report the build, platform, role, ordered package versions, member, expected result and first divergent diagnostic. Remove private paths, tokens and player identifiers. Do not send a save.

If a review changed, preview it again. After an interruption, check the active profile generation and run verify before retrying. If loading fails, stop the test runtime and restore the previous profile, runtime and settings together. Confirm the previous archives still verify and run Doctor again. Do not modify a save, relabel a binary or automatically retry a call whose outcome was uncertain.
