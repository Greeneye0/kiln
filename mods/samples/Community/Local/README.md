# Build and try C# community libraries

These are independent Kiln mods. Each publishes a package or imports a few named members through a JSON contract. A consumer can compile while the provider is absent. The [SDK project](Shop/Shop.csproj) imports the [pin](../contracts/market.contract.json) and its [manifest](Shop/kiln.mod.json) tells the loader which members it needs. The [mod](../Shop/ShopMod.cs) binds once and queries only during an eligible tick.

Use a matching framework, CLI, checker and SDK. `apiVersion` is the mod API floor: `0.2.63` for existing local members and `0.2.64` for author-defined `gameFunction` members (`Orchard`). It does not name a Kiln distribution. The examples in the parent directory that use `=0.2.63-libraries.1` exercise an older test binding. They share C# source with these projects. Build the projects here to get the correct metadata and assembly pins. Never edit a compiled package to change its target.

## Give a modder editable projects

The [source exporter](export.py) creates a ZIP with 29 independent C# projects, the Amber data pack and [instructions for the recipient](AUTHORING.md). Point it at a packed SDK from this build with the matching API package beside it. The source archive does not bundle the MDK. The recipient needs the same trusted package feed.

```sh
python3 -I mods/samples/Community/Local/export.py ./sdk/Kiln.Sdk.YourVersion.nupkg ./library-examples.zip
```

Replace `YourVersion` with the SDK package version. The exported projects use the NuGet SDK and local copies of the contract pins. They can be built outside this repository. From the extracted `examples` directory, run `python3 -I selection.py build quotes ./quote-packages` for one complete group, `python3 -I selection.py build orchard ./orchard-packages` for the `gameFunction` group, or `python3 -I selection.py build all ./sets` for all nine. Each group gets a separate directory and review lock.

## Build from this checkout

Run these commands from the repository root with .NET 10, Bash, Python 3 and `sha256sum`. Choose a fresh absolute path for each output. You can start with just the first command.

```sh
bash mods/samples/Community/Local/pack.sh "$PWD/out/example"
bash mods/samples/Community/Local/data.sh "$PWD/out/data"
bash mods/samples/Community/Local/weather.sh "$PWD/out/weather"
bash mods/samples/Community/Local/pack-blocks.sh "$PWD/out/blocks"
bash mods/samples/Community/Local/orchard.sh "$PWD/out/orchard"
```

The scripts build each project with the repository SDK and `KilnPack`. Give consumers the provider's generated `.contract.json` and `.api.md`. Give testers the matching `.kiln` files. Keep provider assemblies out of consumer archives. The checksum list covers the newly built packages. A lock selects a group of those files and pins their SHA-256 digests.

| Selection under `out/` | Mode | Source labels | What to check |
| --- | --- | --- | --- |
| `example/libraries.lock.json` | server | `market shop guild loyalty ledger` | A 100-gold quote becomes 85. Guild and Ledger each see the final value once. |
| `example/travel.lock.json` | server | `travel dungeon timetable` | Timetable prints `Ferry board. Delver denied` and one arrival at `travel:harbor` for the eligible trip. This is a voting example. |
| `example/clock.lock.json` | client | `clockbook chime` | Chime logs the clock reading on a joined client. It sends no request to the server. |
| `example/listeners.lock.json` | hosted | `market shop firstquote quotereminder` | The first listener removes itself. The reminder runs on the next eligible tick of the same world. |
| `data/prices/libraries.lock.json` | server | `market rates shop guild` | Rates submits the named 120% edit. Only after the effective edit reaches the active revision can Shop quote 115. |
| `data/mint/libraries.lock.json` | server | `amber mint mint-shop market shop loyalty guild` | A two-file data pack supplies the rate. With both discounts Mint Shop estimates 103 gold and Shop quotes 85. |
| `weather/libraries.lock.json` | server | `skytime barometer weatherlog cloudwatch almanac` | Two providers observe the same verified catalog operation. Both consumers receive a copied timestamp. |
| `blocks/libraries.lock.json` | server | `wick camp-lights` | The compiled lamp plan and matching applied generation authorize one duration estimate. Requires the Blocks service and a Kiln client. |
| `orchard/libraries.lock.json` | server | `orchard harvester fertilizer frostguard ciderpress tally` | Provider `Orchard` defines `orchard:api.harvest` (`0.2.64` `gameFunction`) and dispatches 3 trees; `Harvester` calls it with 10 trees. With all hooks active expect `Orchard dispatch = 20 fruit` and `Harvester yield = 0 fruit` (cancelled by `FrostGuard`, still observed by `Tally`). Unload `FrostGuard`, `CiderPress` and `Fertilizer` in order for Harvester `48 -> 24 -> 20` and Orchard `20 -> 10 -> 6`. |

Use separate profiles for the price and currency groups. They contain different builds of `market`. Avoid copying an entire output directory into a profile. Some groups deliberately share a provider.

## Review before applying

For the first selection, run the following from the same directory. `init` prints the profile ID. Use that ID if it differs from `market`.

```sh
kiln library checker --verify-bundle
kiln library init --workspace ./price-review --name market
kiln library install --workspace ./price-review --profile market \
  --lock ./out/example/libraries.lock.json \
  --source market --source shop --source guild --source loyalty --source ledger
```

Read the proposed order, versions, hashes and any dependency warnings. Repeat the install command with `--confirm` followed by the complete value from your own preview. Then run the check below.

```sh
kiln library verify --workspace ./price-review --profile market --mode server
```

This creates an offline profile. It leaves game selection and the launcher's active workspace unchanged. For a field test, import those same reviewed archives into a separate test profile with the normal launcher. Select one copy of each owner. See [review and recovery](../../../../docs/kiln/modding/library-install.md) for the difference between file verification and runtime readiness.

## Modder test checklist

- Use a disposable world and profile. Keep the previous profile, packages and settings together. Use an isolated server or client with the matching Kiln bundle. Close the game before changing installed files. Libraries are enabled by default from API `0.2.64`. On API `0.2.63`, set `mods.community_libraries` to `true` in `kiln/kiln.json`.
- Run Doctor. Resolve any binding, installation, dedicated-server or test-package advice. Confirm the intended profile has no duplicate folder or archive for the same owner. Record the Kiln build, game build, platform, process role and package versions.
- Start with Market, Shop and Ledger. Check that no price is reported at the menu. Enter a world and expect 100 gold. On fresh starts add Guild, then Loyalty, remove Guild, then remove Loyalty. Expect 95, 85, 90 and 100 respectively. Inspect the listener order. Remove Market in a copy of the profile. Required consumers should fail clearly. Ledger should keep its own tick.
- Try the role-specific groups separately. Stop and restart a world with a reminder queued. A previous world's message must never appear in the next one. A joined client must never run authority pricing. The travel and currency examples do not move players or spend money.
- For registry and block tests record the applied revision, the observed estimate and any refusal. A missing or conflicting input should withhold the estimate. On a verified dedicated build wait for Weatherlog readiness and an actual weather sample. If the catalog is unavailable, record the build and reason. Do not substitute a guessed timestamp or enable a raw mapping.
- Compare **Declared integrations** with **Last start**. Save the relevant log lines and `kiln library status` output for that boot. Include the first divergence, the exact selection, restart steps and whether it repeats with only the example packages. Remove private paths and player data before sharing.
- For the `orchard` selection, start with `Orchard`, `Harvester`, `Fertilizer`, `FrostGuard`, `CiderPress` and `Tally`. Check that neither dispatch nor caller runs before the world loads, then expect `Orchard dispatch = 20 fruit`, `Harvester yield = 0 fruit`, `Tally observed harvester: 12 trees -> 0 fruit`, and no `Tally after harvester` for the cancelled call. Remove `FrostGuard`, `CiderPress` and `Fertilizer` in turn and expect Harvester `48 -> 24 -> 20` and Orchard `20 -> 10 -> 6`. Removing `Orchard` while `Harvester` is installed must fail cleanly; `Tally` stays active without `Orchard`.

To recover, stop the test process, return to the last intact profile and matching runtime, restore the original setting, and run Doctor again. For an interrupted offline install use `library verify` before repeating the preview. Never force an old confirmation, replace a DLL in place, replay a failed mutation or use an existing player's save to diagnose a package.

See the [author guide](../../../../docs/kiln/modding/community-libraries.md) for custom members, callback lifetimes and portable contract rules. These examples exercise local, synchronous queries, decisions, modifiers, final notices and qualified observations. Live multiplayer admission, durable world changes and general game-function invocation need separate qualification.
