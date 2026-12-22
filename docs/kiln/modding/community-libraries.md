# Writing a community library

A community library gives other mods a stable name for something your mod does. Market can change
its pricing code while Shop keeps asking `market:api.quote` for a price. Each mod ships separately.
The SDK builds Shop from a small JSON contract, so its author never needs Market's DLL.

**Community libraries are on by default with mod API `0.2.64`.** Install the provider and the mods
that use it in the same profile. This version adds [game functions and hooks](#share-a-game-function).
Use the matching host, SDK and checker. A 33.7 host cannot load a `gameFunction` package.

[Enable a library](#enable-a-library), [build a provider](#build-your-first-provider),
[use a provider from C#](#import-only-what-you-use) or [export an API to Lua](#publish-an-api-for-emf-lua).
For a walkthrough with the release downloads, see [Community libraries on the wiki](https://frostdev.io/kiln/wiki/community-libraries).

## Enable a library

Enable the provider and the mods that use it in the same profile. Run Doctor, restart the game or
dedicated server, and check `kiln.log` after entering a world. Kiln checks the installed packages
and their versions. It never downloads missing libraries for you.

On a fresh install or upgrade to API `0.2.64`, no configuration edit is needed. Kiln respects an
explicit `"community_libraries": false` under `mods` in `kiln/kiln.json`. To undo that choice,
stop the process, remove that setting or set it to `true`, then restart. To opt out, disable
dependent mods first and set it to `false`. Keep your other settings intact.

Kiln 33.7 (API `0.2.63`) requires `"community_libraries": true` under `mods` and supports
the earlier library contracts only. See [installation and recovery](library-install.md).

### Libraries on Kiln 1.x

Kiln 1.x keeps library binding 1. Keep the package's `apiVersion` at `0.2.63` or `0.2.64` when you
build with a 1.x SDK. Game functions require `0.2.64`. The runtime API must be a release version
such as `1.0.0`. An API with a prerelease or build suffix and any 2.x API are ineligible. The exact
test fixture `=0.2.63-libraries.1` never loads on an installed host.

The launcher checks the setting, installation receipt, runtime bundle and binding marker. For 1.x
it verifies the installed hashes of the marker, core, host, API, Blocks and Hooks. At startup the
host checks the running core and its managed components independently. Their product versions
must agree, even when the mod API has a lower patch version. The host also checks the package's
dependencies, role and available services. A successful preview cannot guarantee those live checks.

Libraries that use `Kiln.Blocks` product queries or `Kiln.Hooks` game functions refer to those
assemblies by the Kiln release they were compiled with. A verified 1.x host can use its own service
for either of these references without repacking the library.

- `0.2.0.0` from an unchanged library compiled with Kiln 0.2.0
- The host's own release or an earlier 1.x release. For example, a library built against `1.0.0.0`
  loads unchanged on Kiln 1.0.1 or 1.1.0.

A library that references `1.1.0.0` needs a verified Kiln 1.1.0 or later 1.x host, even when its
`apiVersion` is still `0.2.63` or `0.2.64`. Kiln 1.0.x and every 0.x host refuse that reference.
A 1.x host with an older service names the release the library needs. To support older hosts,
compile with the oldest Kiln release you support. Other 0.x identities, 2.x identities and
references newer than the host never cross releases. A package cannot supply its own copy of
either assembly.

Calls stay inside one process and world. An authority member runs on a dedicated server or the hosting
player's server tick. A client member runs on the local client tick. Installing a library on the server
doesn't make it callable from a remote client or download it for guests.

## What can another mod do?

| What the author wants | How to do it |
| --- | --- |
| Return a value to C# during the current tick | Declare a query with `Provide`. The caller uses `Bind` and `TryCall`. |
| Let mods vote or change a value | Define a decision or modifier. Run it at a point in your own logic and use its result. |
| Publish a fact after something happens | Define a notice. Subscribers get a copy and cannot change the completed event. |
| Get a request from a local EMF Lua script | Explicitly export the function with `Context.EmfLua.Provide`. The script gets its reply on a later tick. |
| Read the existing weather sample in 33.7 | [Observe its timestamp](#observe-a-shared-game-operation) on a qualified dedicated server. This is the only game operation that 33.7 shares directly through `Context.Libraries`. |
| Offer a new game operation to other mods | From API `0.2.64`, publish a `gameFunction` and choose the actions other mods may take. |
| Intercept calls from the game itself | From API `0.2.64`, the provider connects a checked game callback. Consumers subscribe by contract. |

Lua `Hook` callbacks receive notifications from their publisher. The synchronous game function stages below use C#.

## How the pieces fit

Suppose your Shop mod needs a price. Market owns the pricing code and publishes a small description of how
to ask for a quote. Shop declares which versions of Market it can work with. The SDK turns that description into
a C# name, `Market.Api.Quote`. Kiln connects Shop to the installed copy of Market when both load.

Market decides where other mods can participate. In the sample, Shop asks for a quote of 100 gold. Loyalty
takes 10 off, then Guild takes another 5 off. Ledger hears the final quote of 85. Remove Loyalty and the next
quote is 95. A quote alone never spends any gold.

For a dedicated server example, Skytime publishes a copy of the signed timestamp from a weather sample.
Barometer and Weatherlog can listen to that event. The offline tests exercise the dispatcher with a simulated
world. They cannot establish that a particular server produces samples in play.

## Try the C# examples

Start with a matching SDK, host, API and CLI. The [installed examples](../../../mods/samples/Community/Local/README.md)
use library format 1, binding 1 and an explicit Gate generation. Orchard and its consumers declare
`"apiVersion": "0.2.64"`. The earlier examples keep their `0.2.63` minimum.
The SDK records the binding in the assembly. The exact prerelease `=0.2.63-libraries.1` is for isolated
tests. Rebuild that source with the matching SDK. Editing the manifest alone cannot retarget it.

Import `Kiln` and `Kiln.Contracts` for the mod snippets.

## Build your first provider

Use .NET 10 with the matching `Kiln.Api`, `Kiln.Sdk` and `Kiln.Templates` packages in a local `sdk` directory. In Bash, start next to that directory. Keep a single version of each package in this feed.

```sh
dotnet new install ./sdk/Kiln.Templates.*.nupkg
dotnet new kiln-library -n AcmeMarket -o AcmeMarket --feed "$PWD/sdk"
dotnet build AcmeMarket/AcmeMarket.csproj -c Release -t:KilnPack -p:KilnPackageOutputPath="$PWD/packs"
```

The template gives the provider the ID `acme-market`. Its public operation is `acme-market:api.quote`. The generated key uses `Acme_2Dmarket` to preserve the hyphen. Use the spelling in the generated page. Share `acme-market.contract.json` and `acme-market.api.md` from `AcmeMarket/obj/Release/net10.0` with the consumer author. Testers need the built `.kiln` from `packs`.

For a complete dependency group, extract the matching `kiln-library-examples` source ZIP beside `sdk`. Inside `examples`, run `python3 -I selection.py build quotes ./quote-packages`. Follow the [offline installation guide](library-install.md) to review the five packages. With all five packages enabled on the host, look for `Shop quote = 85 gold` in the current log. With Loyalty disabled on the next run, expect 95. The sample ID `market` belongs to a separate provider. Its consumers cannot bind to `acme-market` without changing their references and rebuilding.

## Find a contract to import

Choose the example that matches your process. Each generated page gives the exact package version, the member's JSON declaration for `libraries.uses` and C# code for `OnLoad`. Copy the matching `.contract.json` into the consumer project. The [sample guide](../../../mods/samples/Community/Local/README.md) explains how to run each group.

| Group for `selection.py build` | Public contracts | What to try |
| --- | --- | --- |
| `quotes`, `listeners` | [Market 2.3.1](libraries/market.api.md) | Modify a price in order, publish a final notice and dispose a subscription. |
| `travel` | [Travel](libraries/travel.api.md) | Compose a decision, query prerequisites and receive a notice. |
| `clock` | [Clockbook](libraries/clockbook.api.md) | Bind a client-only call in a joined client. |
| `prices` | [Market 2.5.0](libraries/market-prices.api.md) | Require an applied price edit. This selection supplies its own version of Market. |
| `mint` | [Mint](libraries/mint.api.md) and [Market 2.3.1](libraries/market.api.md) | Combine a data-only currency declaration with another provider's quote. |
| `weather` | [Skytime](libraries/skytime.api.md), [Barometer](libraries/barometer.api.md) and [Weatherlog](libraries/weatherlog.api.md) | Observe one qualified dedicated-server operation under two names, then query the latest timestamp. |
| `blocks` | [Wick](libraries/wick.api.md) | Resolve a typed query against an applied block plan. |
| `orchard` (API `0.2.64`) | [Orchard](libraries/orchard.api.md) | Call, edit, cancel, override and observe a harvest across six independent packages. |

## Share a game function

Suppose the game has an action that Kiln doesn't yet expose. One author can supply the integration
in a provider mod. Other authors can call it or change what happens when the **game itself** runs it.
Kiln tracks the name in its function registry, orders the hooks, reports conflicting overrides and
removes registrations when their owner unloads. This works without adding each new function to Kiln's
built-in catalog.

### What Kiln manages

The provider publishes one entry under a name such as `orchard:api.harvest`. The game, the
provider and other mods can all start a call. Each call uses the same list of hooks, including
subscriptions made through `GameFunctions`. A cancellation ends the action before the original
runs. If several mods override it, the last eligible override wins. The winner can call the
original once. Check **Conflicts** to see which override won.

Use the imported contract for C# consumers. Kiln checks the declared modes, side and argument
types. For example, a provider can allow observation while withholding `call` so a mod can
watch an action but cannot start it. A provider is responsible for its own game mapping and
for updating that mapping when the game changes.

### Choose where the action comes from

* **Your own C# logic.** In `OnLoad`, call `Context.Libraries.Define(Orchard.Api.Harvest, HarvestOriginal)`.
  Keep the returned source. On the world tick, `source.Dispatch(Context.Libraries.World, 3u)` runs the
  registered hooks around your original. Calling `HarvestOriginal` directly skips those hooks.
  [Orchard](../../../mods/samples/Community/Local/Orchard/OrchardMod.cs) uses this approach.
* **An existing game action.** In `OnLoad`, use `LibraryGameAdapter.Attach` in place of `Define`.
  Load the provider's shipped mapping with `Symbols.LoadShipped()` first. Pass `Context.Libraries`,
  the generated key and a checked, provider-owned `SigDescriptor` to `Attach`.
  Check `Ok` and report `Reason` if attachment fails. If installation is pending, follow
  `Adapter.HookState` and `Adapter.HookReason`. The adapter routes game calls and mod calls
  through the same chain. The [test provider](../../../managed/tests/LibraryFixtures/OrchardEngine/OrchardEngine.cs)
  shows the entire registration against a simulated harvest action. Its game symbol is fictional.
* **An existing checked callback with a different shape.** Use `LibraryGameAdapter.Create` and call
  `DispatchFromGame` from the provider's callback. Convert to the declared portable values there.
  Supply a direct original if you advertise `call`. Check `Disposition` and `OriginalInvoked` before
  applying the result. Never repeat an action that already ran.

### Package the provider

A provider that uses `Attach` or `Create` needs the `Hooks` service. Consumers that use only
the typed contract can leave it out. They may still request it for hooks of their own. Omit `advanced` and `native` in new manifests.
Enable `AllowUnsafeBlocks` for the classes generated from your sigdb files.
In the [provider project](../../../managed/tests/LibraryFixtures/OrchardEngine/OrchardEngine.csproj),
request the service and copy the mapping into the mod folder. For a server provider, put these
elements inside `<Project>`.

```xml
<PropertyGroup>
  <KilnServices>Hooks</KilnServices>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
</PropertyGroup>
<ItemGroup>
  <None Update="sigdb/server.json" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

For a client mapping, use `sigdb/client.json`. The SDK reads these files during compilation.
The `None` entry also puts the matching file in the `.kiln` archive so `Symbols.LoadShipped()` can
find it at runtime. Check the archive for the mapping and leave `Kiln.Hooks.dll` out.
Kiln supplies that assembly. The provider maintains the mapping for each supported game build.

The direct adapter accepts one to seven by-value scalar arguments and one scalar result
on the matching world tick. A function with a different calling convention needs its own integration.
World, role and thread checks still apply when the game initiates the call.

### Decide what others may do

Declare a `gameFunction` in [`libraries.provides`](../../../mods/samples/Community/Local/Orchard/kiln.mod.json).
Give other authors your generated `.contract.json` and [API page](libraries/orchard.api.md).
They declare the dependency and import the same member in `libraries.uses`. Consumers need neither
the provider's assembly nor its game mapping.

| Mode | What the consumer does |
| --- | --- |
| `call` | [Harvester](../../../mods/samples/Community/Local/Harvester/HarvesterMod.cs) binds once in `OnLoad` and uses `TryCall` on the current world tick. Omit this mode to offer hooks only. |
| `before` | Inspect or pass the request. The highest priority runs first. Equal priorities follow registration order. |
| `edit` | A `Before` handler can return `Edit` to pass a replacement request to the next handler. |
| `cancel` | A `Before` handler can return `Cancel` with the final reply. Kiln skips the remaining before handlers, the original, overrides and typed after handlers. [Numeric hooks](../services/hooks.md#share-a-hook-with-another-mod) can still clean up after cancellation. |
| `override` | The most recently registered eligible override wins. It may call `original.Invoke` once, synchronously, during that invocation. The next eligible override takes over when the winner leaves. |
| `after` | Read the input and successful result after the original or override. The result is final. Lower priorities run first, with the latest registration first on a tie. |
| `observe` | Read the final input and reply, including a cancelled action. The observer cannot change the outcome. |

Use `effect: "query"` for a read and `effect: "mutation"` for a change to the world. A query
cannot start a mutation through a nested call. An interrupted action may already have
affected the world. Check the [outcome](#handle-a-failed-reply) before deciding what to do next.

### Try the chain with six mods

From the matching examples ZIP, run `python3 -I selection.py build orchard ./orchard-packages`.
[Review the selection](library-install.md) and enable all six mods in a disposable server or hosted
profile. The example simulates fruit counts and leaves actual trees alone.

* **Orchard starts with 3 trees.** Fertilizer adds 2, CiderPress doubles 5 to 10 and invokes the
  original. Orchard returns 2 fruit per tree. Expect `Orchard dispatch = 20 fruit`.
* **Harvester asks for 10 trees.** Fertilizer raises that to 12. FrostGuard cancels at 10 or more.
  Expect `Harvester yield = 0 fruit`. Tally observes the zero even though its after handler did not run.
* **Remove FrostGuard.** Harvester now gets 48. Remove CiderPress as well and it gets 24.
  Remove Fertilizer and it gets the original 20. Leave Orchard enabled while Harvester needs it.

Look up `orchard:api.harvest` with `Registries.GameFunctions.Find` or `GameFunctions.Find`.
The live entry is marked `community`. Inspect **Tools** for status and subscriber counts.
When the provider unloads, the entry disappears. After a reload, look it up again and acquire
a fresh binding. The name and numeric ID identify the function across loads. Neither grants
access to the provider's underlying game address.

Orchard is a teaching example. Its harvest and tree count are simulated. Running the example
checks the interaction between six mods without adding trees or fruit to a world.

## Publish an API for EMF Lua

An ordinary C# mod can expose selected operations to scripts through `Context.EmfLua`. The
[PriceBoard provider](../../../mods/samples/Community/EmfQuotes/PriceBoard/PriceBoardMod.cs) and
[Lua consumer](../../../mods/samples/Community/EmfQuotes/lua_quotes/main.lua) work without other market packages.
No Advanced or Native flag is needed.

1. In `OnLoad`, call `Context.EmfLua.Hook("events.quoted", 1)` and keep the returned channel.
   Call `Context.EmfLua.Provide("api.quote", 1, handler)` to register the function. Kiln prefixes both names
   with the owning mod ID. For PriceBoard the caller uses `priceboard:api.quote`.
2. Accept the script ID and a copied `JsonElement`. Check the fields, ranges, permissions and current game
   state in your own handler. The script ID identifies a local script. It does not identify a player.
   Return a JSON value with `JsonSerializer.SerializeToElement`. Describe expected errors as part of the result.
   If a handler throws, only a generic failure crosses to Lua.
3. Call the channel's `Publish` with a JSON snapshot during your tick or a checked authority observation.
   Share only data all local subscribers may see. A false result means Kiln could not queue the notification.
   A listener runs later in its own Lua environment. It cannot alter a decision in progress.

The default role is `LibraryRole.Authority` on a dedicated server or a host. Use `LibraryRole.Client` for
a joined client's local integration. A `side: "client"` mod exports only `LibraryRole.Client`, and an ordinary
`side: "server"` mod exports only `LibraryRole.Authority`. When Kiln's bundled Lua host is not active, registration
still succeeds and `Publish` returns `false`. There is no remote call or automatic export of C# members. If the
handler calls another C# library, declare its import and bind during setup as usual. Kiln attributes
the library call to the C# adapter. See [Lua limits and failure handling](../emf-lua-api.md#calling-a-c-mod-from-lua).

Read the exports back (API contract, section 5; since 1.0). `Context.EmfLua.Exports` is one mod's, as registered:
each an `EmfLuaExportInfo` with the full `Name` (`priceboard:api.quote`), the `Member`, `Major`, `Role`, `Hook` (a
channel from `Hook`, else a function from `Provide`), the `Mod`, `Mine` for the calling mod's and a `DisplayName`.
`EmfLua.AllExports` is every loaded mod's, by mod id, and `EmfLua.FindExport(name, major, role)` finds one by the
name a script calls (`priceboard:api.quote`): another mod sees what a script can call before it relies on it. Never the
handler or the channel. Empty (null) once the mod unloaded and for a late call. An export registered in `OnLoad` reads
back at once, so a mod that loads before another one does not see that one's exports from its own `OnLoad`. Any thread.

## Give a package a public name

The loader takes the owner from the selected manifest. In [Market's manifest](../../../mods/samples/Community/Local/Market/kiln.mod.json) the local name `api.quote` becomes `market:api.quote`. The SDK generates `Kiln.Contracts.Market.Api.Quote` inside each authorized project. A C# namespace grants no rights. The contract carries the kind, member version, input and output, units, effect, role, scope and legal thread.

Direct observers and providers use the same manifest rules as other C# mods. Omit the legacy `advanced` and `native` flags. The host still checks the contract, the game build and which mod owns the registration.

Use small lower-camel segments. Dots separate areas. Avoid a leaf that is also a parent, such as `api.quote` and `api.quote.net`. The SDK rejects that pair. For package IDs, punctuation is encoded by character code so `my-mod`, `my.mod` and `my_mod` stay distinct. The generated page always uses the actual C# spelling.

For a provider, declare each member in `libraries.provides`. Keep `format` and `binding` at 1. Record the Gate generation the package already uses. Changing a Gate generation affects data composition. Use `kiln library migrate kiln.mod.json --frozen 0` to preview an explicit pin for a package whose existing generation was 0. Review the output before replacing any file.

Register the declared endpoints synchronously during setup. [MarketMod.cs](../../../mods/samples/Community/Market/MarketMod.cs) defines two sources and supplies a query handler.

```csharp
_discount = Context.Libraries.Define(Market.Api.Discount);
_quoted = Context.Libraries.Define(Market.Api.Quoted);
Context.Libraries.Provide(Market.Api.Quote, Quote);
```

A setup failure revokes the staged members together. Keep world work out of setup. Queries must return synchronously. Validate both the request and domain limits before producing a result. A quote in this fixture never debits a player. For an unpredictable or failed effect, inspect the recorded status and avoid automatic retries.

Keep `OnLoad` and `OnUnload` synchronous. Kiln publishes a complete set of
bindings after setup returns. When retirement starts, Kiln closes admission
to new callbacks and lets active callbacks finish before releasing the owner.
An `async void` override returns control on the first incomplete await. The SDK
reports `KILN042` for that override, even when inherited from a library base class.
Bind in `OnLoad`, then start world-dependent work on an eligible tick.

## Import only what you use

1. Choose a local provider archive. Inspect it with `kiln library list market-2.3.1.kiln` and `kiln library show market-2.3.1.kiln market:api.quote`.
2. Save its public contract with `kiln library add market-2.3.1.kiln --out contracts/market.contract.json`. Create the parent directory first. Use `--sha256` with a separately verified archive hash to enforce the exact source. The tool refuses an existing destination. Commit the JSON pin alongside your project.
3. Add `<KilnLibraryReference Include="contracts/market.contract.json" />` in an MSBuild `ItemGroup`. Add a direct package dependency and the precise members in your manifest. The [Shop project](../../../mods/samples/Community/Local/Shop/Shop.csproj) and [Shop manifest](../../../mods/samples/Community/Local/Shop/kiln.mod.json) show both declarations. The project item alone never supplies a grant.
4. Import `Kiln` and `Kiln.Contracts`. Bind once during setup, then use the current world on the authorized tick. See [ShopMod.cs](../../../mods/samples/Community/Shop/ShopMod.cs) for the complete code.

```csharp
private LibraryBinding<(string currency, long amount), long> _quote;

public override void OnLoad()
{
    _quote = Context.Libraries.Bind(Market.Api.Quote);
    Context.Tick.Pre += OnTick;
}

private void OnTick(in TickInfo tick)
{
    var result = _quote.TryCall(Context.Libraries.World, ("market:gold", 100L));
    if (result.Succeeded) Log.Info($"Quote = {result.Value} gold");
    else Log.Info($"{result.Reason} {result.Remedy}");
}
```

Shop accepts Market package `^2.3` and quote member `^1.0` with major 1. Both ranges must match. So must the public shape, including the names and order of record fields. Future member additions leave unchanged imports usable. Changing gold to silver breaks an existing quote contract, even if the CLR types and version strings stay the same.

If the owner's generated name is already a class in your project, drop
`using Kiln.Contracts;` and bind the full key, such as
`Context.Libraries.Bind(global::Kiln.Contracts.Market.Api.Quote)`. This also
works when the owner's ID is `mod` and your base class is `Kiln.Mod`. Member names
such as `api.getType` keep their spelling as `Api.GetType` in C#.

### Use the same local name from different providers

[Mint](../../../mods/samples/Community/Mint/MintMod.cs) implements
`mint:api.quote` and calls `market:api.quote`. Its own key is `Mint.Api.Quote`.
It binds the other provider's key with `Context.Libraries.Bind(Market.Api.Quote)`.
Declare a direct dependency and an import for each external provider. Add each
provider's public reference once. Changing reference order cannot change which
method a key selects.

Use the spelling in the provider's generated API page. The SDK escapes punctuation
in owner IDs and adds an underscore for a leading digit or a repeated enclosing
class name. These keys can coexist in the same consumer, even with different
result types.

| Public ID | C# key under `Kiln.Contracts` |
| --- | --- |
| `my.mod:api.quote` | `My_2Emod.Api.Quote` |
| `my-mod:api.quote` | `My_2Dmod.Api.Quote` |
| `my_mod:api.quote` | `My_5Fmod.Api.Quote` |
| `9shop:api.quote` | `_9shop.Api.Quote` |
| `api:api.quote` | `Api._Api.Quote` |

### Check package and contract compatibility

The SDK checks the entire pinned contract, including members your project does not use. If a hash is stale, regenerate the pin from the selected archive. Public member rows and JSON object properties may be reordered. The order of fields inside a record remains part of its signature. The offline reader, generated test provider and consumer build all require one to 128 distinct public members.

Set an optional package dependency only for a feature you can omit. Missing optional members leave the base mod usable. [Ledger](../../../mods/samples/Community/Ledger/LedgerMod.cs) checks its subscription and keeps its own tick. A present optional package must still satisfy the existing package version rule. The package holds one DLL of your own. See [what your DLL may use](#what-your-dll-may-use) for the assemblies it can refer to. A hidden optional assembly reference in the base DLL fails package checks.

For example, Ledger can start without Market. If you then add Market 3.0,
Ledger's `^2.3` requirement keeps the incompatible package from starting.
Ledger keeps running. Check the IDs and versions in the refusal, including
any explicit `incompatible` entries. Add a compatible version, then reload
Ledger so its `OnLoad` can subscribe.

You can remove and add a listener during a tick while the same optional provider
is active. If the provider appeared after your mod loaded, or was unloaded and
loaded again, `Subscribe` returns `Unavailable` and names the mod to reload.
Reloading the consumer selects the new provider even if its version is unchanged.

Suppose you use the reloadable archives and Ledger started without Market.
You install Market and then load a report mod that depends on Ledger.
Updating Market leaves both consumers alone. Once you reload Ledger, it selects Market and
the report mod reloads with Ledger. From then on, updating Market reloads
all three together. A report mod that needs its own prices must still declare
its own Market dependency and import the pricing contract.

If you unload an optional provider, consumers keep their other dependencies.
Ledger can continue without Market. A mod that requires Market, such as Shop,
must be removed first. A package needed only by Market no longer causes
Ledger to reload once Market is gone.

Suppose Shop requires exactly Market 2.3.2, but you started with 2.3.1.
When you update Market to 2.3.2, the host retries Shop and any consumers
that were waiting for Shop. Each must still be enabled at the same path
and waiting for the same dependency. If you change a consumer's side or
switch between a required and optional dependency, review the profile and
load that consumer explicitly. Newly added files, moved copies and
packages you unloaded stay out of this retry. A waiting consumer that
needs a folder instead of a recoverable archive requires a restart.

If Shop needs new versions of both Market and Travel, you can update
them in either order. The first update leaves Shop waiting on the other
provider. Shop starts when both running versions satisfy its requirements.
Staging both archives on disk does not change either running version.

Each provider update stages its affected consumers with it. If a callback
is still running, the host reserves the selected package IDs and paths
while it waits. A second update that would change the same waiting
consumer can return `Unavailable`. Retry it after the first update finishes.
Other packages can still load. The accepted update uses the archived bytes
it checked.

If setup fails and recovery succeeds, the previous packages run again
and the waiting consumers stay blocked. Fix the named package on disk
and retry the provider update. If recovery fails, stop and repair the
set before restarting.

When several dependencies conflict, the host lists the incompatible package
ranges and required member mismatches together. Start with the named versions
and fields. For an indirect failure, follow the dependency chain in the state
report to the last provider. Check that provider's own report for the mismatch.

## What your DLL may use

A mod with a contract uses Kiln like any other mod. Name the services you need in `KilnServices`, whether the mod
provides members, uses them or does both.

* **Every service the SDK offers is allowed,** such as `Vfx`, `World`, `Players`, `Blocks` and `Hooks`. The package never
  contains Kiln's DLLs. The running Kiln supplies them.
* **Another mod's DLL is refused** with `KILN042`, and so is a second DLL in your package. Use the other mod's contract.
* **Two uses need more than the service.** `Blocks.Query` and `PlanQuery` need clients `kiln` or `mod` and an imported
  [block query](#ask-about-a-compiled-block). Providing a `gameFunction` binds the mod to the host's own Hooks service.

Kiln 0.2.0-dev.33.26 and older refuse a contract mod that uses these services. Ask for 0.2.0-dev.33.27 in `kiln.mod.json`:

```json
"dependencies": { "kiln": ">=0.2.0-dev.33.27" }
```

The build warns with `KILN044` and prints this line when your manifest still allows an older Kiln. If a player's Kiln has no
service of that name, the mod does not load, and `kiln.log` names the mod and the service.

## Share visual effects

A library can keep the effects and let other mods play them. This one has the ID `sparks`, its
[VFX blocks](vfx.md) and `<KilnServices>Vfx;World</KilnServices>`. It provides one member:

```json
{
  "name": "api.play", "version": "1.0.0", "kind": "call",
  "role": "authority", "thread": "serverTick", "scope": "world", "effect": "query",
  "input": { "fields": [
    { "name": "effect", "type": "text", "maxBytes": 64 },
    { "name": "x", "type": "f32" }, { "name": "y", "type": "f32" }, { "name": "z", "type": "f32" },
    { "name": "tint", "type": "u32" }, { "name": "size", "type": "f32" }, { "name": "speed", "type": "f32" }
  ] },
  "output": "bool", "units": "played"
}
```

`effect: "query"` is right here: the call changes nothing in the world. The provider plays the effect with Kiln's own call.

```csharp
public override void OnLoad() => Context.Libraries.Provide(Sparks.Api.Play, Play);

private LibraryAnswer<bool> Play((string effect, float x, float y, float z, uint tint, float size, float speed) ask)
{
    var tint = new Color((byte)(ask.tint >> 16), (byte)(ask.tint >> 8), (byte)ask.tint);
    var handle = Vfx.PlayAt(VfxId.Named(Context, ask.effect), new WorldPosition(ask.x, ask.y, ask.z),
        parameters: new VfxParams().Set("color", tint).Set("size", ask.size).Set("speed", ask.speed));
    return LibraryAnswer<bool>.Accept(!handle.IsNone);
}
```

The mod that uses it declares the dependency and the member, adds `sparks.contract.json` as a `KilnLibraryReference` and
binds the key. It needs no DLL of the library. This one requests `World` and `Chat` for its own command.

```csharp
private LibraryBinding<(string effect, float x, float y, float z, uint tint, float size, float speed), bool> _play;
private readonly Queue<WorldPosition> _bursts = new();

public override void OnLoad()
{
    _play = Context.Libraries.Bind(Sparks.Api.Play);
    Context.Tick.Pre += OnTick;
    Commands.Register("burst", ctx => { if (World.Position(ctx.Source.Player) is { } at) _bursts.Enqueue(at); });
}

private void OnTick(in TickInfo tick)
{
    while (_bursts.TryDequeue(out var at))
    {
        var reply = _play.TryCall(Context.Libraries.World, ("burst", (float)at.X, (float)at.Y, (float)at.Z, 0x40A0FF, 2f, 0.5f));
        if (!reply.Succeeded) Log.Warn($"{reply.Reason} {reply.Remedy}");
    }
}
```

* **Call from your mod's own tick** (`Context.Tick`). A call straight from a chat command, a key press or a game event is
  refused with `UnauthorizedOrigin`. Remember what to play and play it in the next tick, as above.
* **A record has at most seven fields.** To pass more, use one text field such as `"tint=#40a0ff size=2 count=3"` and read it
  in the provider.
* **One member runs on one side.** For effects that a joined client starts for its own player, add a second member with the
  role `client` and the thread `clientTick`.
* **The effects belong to the library,** not to the mod that asked. An effect that runs until it is stopped ends when the
  library unloads or reloads, and it goes on when only the mod that asked unloads. `Context.Libraries.Caller` names that mod
  inside the handler: keep the name and stop the effect once `Mods.IsLoaded` says the mod is gone. To let the mod stop it
  sooner, return a number and provide a second member that takes it.

## Choose the right kind

| Kind | Provider | Consumer | How multiple authors interact |
| --- | --- | --- | --- |
| Call | `Provide` | `Bind` then `TryCall` | The admitted owner supplies one implementation. Missing or incompatible requirements block dependent features. |
| Modifier | `Define` then `Apply` | `Subscribe` | Each listener sees the subject, original value and current value. Pass, replace or refuse. The provider validates the final result. |
| Decision | `Define` then `Decide` | `Subscribe` | The first decisive vote wins. The declared default applies when everyone passes. The declared fault policy handles a broken voter. Mandatory provider checks still run. |
| Notice | `Define` then `Publish` | `Subscribe` | Each reached observer sees one immutable final fact. A failed listener cannot undo the result. |
| Function | Dedicated server with the verified catalog operation | `Observe` | Each observer receives a copied value. Compatible declarations share a physical site and retire independently. |

Package dependencies determine readiness. The Points order controls callbacks. Before and after constraints precede numeric priority. Remaining ties use ordinal owner ID and registration order. A cycle produces a diagnostic and the deterministic base order. The [Guild example](../../../mods/samples/Community/Guild/GuildMod.cs) requests priority 0 after Loyalty at priority 10. That yields 100 → 90 → 85. Reversing file discovery produces the same answer.

Remove Loyalty and Guild still runs. The quote becomes 95 gold. The [host snapshot](../../../schema/fixtures/libraries/state/unmatched.json) lists Guild first and records one unmatched “after” request. Only participating listeners appear by name. Check the spelling of the requested ID and whether that owner subscribed to the same member. Declare a required dependency separately if your mod cannot work without it.

When debugging a chain, log both the original and current values. In the
[fixed-amount discount test](../../../managed/tests/Kiln.Host.Tests/LibraryCompositionTests.cs),
two good listeners each take five off 100. The middle listener proposes −1.
Kiln disables it and passes 95 to the last listener, so both observers get 90.
The next quote skips the faulty listener. Removing the first discount then
leaves the last listener starting at 100.

A failed voter follows the decision's declared fault policy until that
registration is removed. With deny on failure, a later allow voter cannot
override the failure. After removal the allow vote can win, and the provider
still checks whether the account is eligible.

The host refuses conflicting new claims together. A later incompatible claim loses to an incumbent. A core reservation takes precedence. A data registry uses its own schema and merge rules. A valid declaration alone cannot establish that an edit took effect. See [the qualification fixtures](libraries-qualification.md) and [portable contract rules](libraries-contract.md).

## Handle a failed reply

Read `Succeeded` before using `Value`. On failure, inspect `Outcome` along with `Status`, `Reason` and `Remedy`.

| Outcome | What happened | How to handle it |
|---|---|---|
| `NeverEntered` | The broker refused the call before a callback ran. | Check the binding, current world and request. |
| `Completed` | The provider answered or deliberately declined. | Respect a refusal. Use the value only on success. |
| `Uncertain` | A callback ran and the answer could not be used. | Check what happened before taking further action. Never replay automatically. |

For example, losing the active price before a quote can give `Unavailable` with `NeverEntered`. Losing it while Market calculates the quote gives `Unavailable` with `Uncertain`. A world change can likewise produce `StaleGeneration` before or during a call. Start a fresh action in the new world.

If the provider throws (`ProviderFault`) or returns a value outside the contract
(`InvalidResponse`), Kiln stops that member. A later call can report
`Unavailable` before entering the provider. Both packages' reports keep the
original reason in the remedy. Check the effect of the first call before
reloading. Never replay it automatically.

An active member cannot re-enter itself, even through a modifier with its own grant. At most 32 calls may be active at once. If the outer call succeeds, the report keeps that result and the latest recursion or depth refusal separately. Look for `lastCallRefusal` in `mods.json` or use `kiln library status`. Its path ends with the member that refused entry. It keeps the last 16 public member names and counts any earlier calls it left out. A listener on an active modifier shares its position in that path. Finish the active call before asking for the same operation again.

## Withdraw a listener

Keep the `LibrarySubscription` that `Subscribe` returns. Call `Dispose()` when the
listener's job is done. Calling it again is safe. Kiln removes the registration
automatically when either participant unloads.

A callback that already started can finish. After disposal, a fresh call through
that callback returns `StaleGeneration`. If the callback was delivering a second
notice, Kiln skips the remaining listeners on that dependent notice. Other
listeners on the original notice still run. A new tick can use the surviving
mod's own bindings. These rules also apply to work queued through `Post`.

Public `Events.On` handlers in a library package start receiving events
after the package is published. They run without permission to start a
library operation. Use the package's `Tick.Pre` entry for a fresh request.
If the owner starts unloading during an event or a tick, the current handler
can finish and later handlers for that owner are skipped. Other packages
continue receiving the event.

For an ordinary event, keep the `EventSubscription` returned by `Events.On`.
Kiln checks whether the listener is available before each entity check,
before reading the current decision and before calling the handler.
Disposing it in a filter skips the remaining checks for that listener.
Disposing it in the handler lets the current call finish and keeps it out of
a nested post. A replacement joins the next post.

During `Events.Post`, the event's `Involves` method and `Result` getter run
as the poster. Keep them free of side effects. `Events.Enqueue` puts a public
event on the bus for the next step. Kiln chooses listeners when it delivers
that event. For work that must end with a particular subscription, use
[`Context.Libraries.Post`](#carry-work-to-the-next-tick).

The [FirstQuote example](../../../mods/samples/Community/FirstQuote/FirstQuoteMod.cs)
logs one quote per subscription by keeping its handle in a field. Do any work
that needs the subscription before disposing it. When the last listener was
removed deliberately, the host reports `Unbound` with no action needed. A failed
handler still needs attention. A replacement provider starts a fresh generation.

If your mod subscribes twice and one listener fails, the surviving listener still
receives notices. The host reports the import as `Ready` in an active world and
warns about the disabled listener. Check the provider's ordered list to see the
status and call count for each registration.

Check `subscription.Readiness` for a single registration. When a listener
throws or returns an invalid proposal, its state changes from `Ready` to
`Disabled` and its revision changes. The status distinguishes `ProviderFault`
from `InvalidResponse`. Disposing that listener moves it to `Stale`.

```csharp
private LibrarySubscription? _firstQuote;

public override void OnLoad()
{
    _firstQuote = Context.Libraries.Subscribe(Market.Api.Quoted, OnQuoted);
}

private void OnQuoted(long price)
{
    Log.Info($"First quote = {price} gold");
    _firstQuote?.Dispose();
}
```

## Carry work to the next tick

Call `Context.Libraries.Post(world, callback)` from an admitted local entry. Check the returned status.
Acceptance means the owner has queued work. Delivery still needs the same world, role, participant
generations, live subscriptions and applied inputs. A second post keeps those requirements. Disposing
the original listener cancels its outstanding work, including work queued by a nested helper. A fault
closes the failed listener or operation and leaves unrelated work alone.

Kiln delivers accepted posts in order on the owner's next tick for that role.
Canceling a post frees its slot immediately. New posts made while the queue
is draining wait for the following tick. A change of world discards pending
work for that role and leaves the other role's posts in order.

The queue holds at most 64 entries per owner. A chain of posts can keep at most 96 distinct owners
and 96 bindings. Breadth beyond either limit returns `DepthExceeded`. A public event, inbound peer query
or game action callback has no local scheduling grant. A checked observation can post a copied
fact. It keeps its read-only restriction on the next tick.

The [QuoteReminder example](../../../mods/samples/Community/QuoteReminder/QuoteReminderMod.cs)
uses the same notice as FirstQuote. It schedules the first price for the
next tick and waits until delivery to dispose its subscription.

```csharp
private LibrarySubscription? _quotes;

public override void OnLoad()
{
    _quotes = Context.Libraries.Subscribe(Market.Api.Quoted, OnQuoted);
}

private void OnQuoted(long price)
{
    var status = Context.Libraries.Post(Context.Libraries.World, _ =>
    {
        Log.Info($"Reminder = {price} gold");
        _quotes?.Dispose();
    });
    if (status == LibraryStatus.Success) Log.Info($"Queued quote of {price} gold");
    else Log.Info($"Could not queue the reminder. {status}");
}
```

Disposing the listener immediately after `Post` would cancel the reminder.
If two quotes arrive before the next tick, the first delivered callback
removes the listener and cancels the second reminder. If the caller, provider
or listener reloads before delivery, only a fresh quote can start a new reminder.

## Observe a shared game operation

[Skytime](../../../mods/samples/Community/Local/Skytime/kiln.mod.json) declares `skytime:api.sample` as a server-tick observation. Its [mapping](../../../mods/samples/Community/Local/Skytime/gameFunctions.json) selects the `now` argument of `weather.sampleAt`. The host accepts this precise read-only projection on a qualified dedicated build. A package cannot choose a target address, request a different argument, invoke the operation, or change its result.

[Weatherlog](../../../mods/samples/Community/Local/Weatherlog/WeatherlogMod.cs) imports that member, keeps the subscription and publishes a query that requires the subscription to remain ready.

```csharp
_source = Context.Libraries.Observe(Skytime.Api.Sample, Record, priority: 10);
Context.Libraries.Provide(Weatherlog.Api.Last, Last, _source);
```

`Record(long timestamp)` receives only the copied timestamp. Treat it as an opaque signed value in `sampleTimestamp` units. Keep callbacks short. Record the current `LibraryWorld` with the value and reject a lookup in a different world. Equality compares the issuing owner, epoch, role and status. Only a fresh host check establishes current authority. A ready subscription may still be waiting for its first sample.

[Barometer](../../../mods/samples/Community/Local/Barometer/gameFunctions.json) maps the same argument under a different public ID. [Cloudwatch](../../../mods/samples/Community/Local/Cloudwatch/CloudwatchMod.cs) posts its first notification to the next eligible tick. [Almanac](../../../mods/samples/Community/Local/Almanac/AlmanacMod.cs) reads the latest value from Weatherlog. If several samples arrive before that tick the two readings can differ. Removing Barometer retires its consumer while Weatherlog can continue. If the build, operation or world cannot be verified, check the subscription's `Readiness` and skip dependent work. No sample is synthesized.

## Quote from a verified data source

The [Mint sample](../../../mods/samples/Community/Local/Mint/kiln.mod.json) puts a currency
rate in a two-file [Amber archive](../../../mods/samples/Community/Local/Amber/kiln.mod.json).
Mint declares the required package and the exact field it needs, then registers
`ProvideFromNumber(Mint.Api.Quote, Quote)`. Kiln passes the verified rate to the
handler. Mint calls the existing Market API to apply the ordinary discount rules.
Mint Shop only needs the [Mint contract](libraries/mint.api.md).

The host must have the applied registry reader. A file or a generated default alone
cannot authorize a price. A changed cold source needs a restart. For a quote that
specifically requires a live edit to survive composition, use the separate
[Market Prices example](../../../mods/samples/Community/Local/MarketPrices/kiln.mod.json).

## Ask about a compiled block

The [Camp Lights example](../../../mods/samples/Community/Local/CampLights/kiln.mod.json) imports
[Wick's public query](libraries/wick.api.md). Its compiler supplies a typed key and an integer
input to `PlanQuery`. The consumer binds the key in `OnLoad` and passes the binding, the
block handle and the current world to `Blocks.Query` on an authority tick. The host checks
the applied plan and its dependencies again before returning a result or running queued work.
Existing `Plan` calls keep their original hashes and behavior.

This requires a matching host Blocks service, qualified content services and a client level of at least Kiln.
The ordinary TestKit harness cannot establish an applied block. The example estimates duration.
It cannot charge a player or prove an item appeared in a live world.

## Inspect a change

See the generated pages for [Market 2.3.1](libraries/market.api.md) and [Travel 1.0.0](libraries/travel.api.md). The example pack job compares these pages and the public pins against fresh SDK output.

The SDK writes `<owner>.contract.json` and `<owner>.api.md` under the provider's intermediate output. The Markdown contains the typed spelling, setup example, consumer JSON, units, member versions, SHA-256 fingerprints and common refusal remedies. Only the public shapes enter these files. Keep each published contract so you can reconstruct a member's history from your own releases.

```sh
kiln library history market:api.quote previous.contract.json market.contract.json
kiln library diff previous.contract.json market.contract.json
kiln library validate market-2.3.1.kiln shop-1.0.0.kiln
kiln library status path/to/state/mods.json
```

Use `diff` in author CI. It exits 1 on removal or a changed public shape. Review version-only changes and behavior separately. `validate` checks the supplied graph offline. A static preview cannot authorize a switch or attest current availability. `status` describes a host snapshot, including the last reason, effective order and suggested remedy. Recheck after a reload or world transition.

In the launcher, open a mod and expand **Declared integrations**. Compare the requested package range and member range with the selected profile copy. A provider lists the profile mods that request each member, even when a search hides those rows. A changed or missing copy cannot borrow declarations from a newer build. Review multiple local sources before starting. A required client is checked separately on each joining machine. A data pack marked for restart takes effect only after restart.

**Last start** comes from a matching host report. It describes that boot. Check the version, role, dependency chain and suggested recovery there before changing a profile.

## Test a consumer with or without its provider

Create a `KilnHarness` with `CommunityLibraries = true`. Load each separate archive with `LoadLibraryPackage`. If you set `WaitForWorldRunning = true`, check that requests stay unavailable before `ReportWorldRunning()` and wait for the next world proof before asserting replies. [The TestKit tests](../../../managed/tests/Kiln.TestKit.Tests/CommunityLibraryTests.cs) exercise dedicated and hosted roles using the production loader.

To test a late installation, start Ledger on its own. Use the local archive
paths you built for each project. Import `System` and `Kiln.TestKit` and reference xUnit.
Use `Xunit.Assert` to distinguish it from Kiln’s own assertion helper. The first argument to `FindLogs` is the text
to match. The second limits the results to one mod.

```csharp
using var kiln = new KilnHarness(new KilnHarnessOptions { CommunityLibraries = true });
var ledger = kiln.LoadLibraryPackage(ledgerPath);
kiln.Step(3);
var market = kiln.LoadLibraryPackage(marketPath);
var shop = kiln.LoadLibraryPackage(shopPath);
kiln.Step(2);
Xunit.Assert.Empty(kiln.FindLogs("Ledger saw", "ledger"));
kiln.Reload(ledger);
kiln.Step(2);
Xunit.Assert.Single(kiln.FindLogs("Ledger saw 100 gold", "ledger"));
Xunit.Assert.Throws<InvalidOperationException>(() => kiln.Unload(market));
kiln.Unload(shop);
kiln.Unload(market);
Xunit.Assert.True(ledger.IsLoaded);
```

The harness copies each archive. Use `kiln.Reload(market)` and
`kiln.Reload(shop)` to load those copies again. Ledger still has no price
listener until you reload it. The original input files stay untouched.
Each `ModHandle` follows its package through reloads in that harness only.
In a fresh harness, get the new handle from `LoadLibraryPackage` or
`kiln.Mod("market")` before using it.

The starter's root `mod-icon.png` is menu metadata. Keep it there if
you plan to reload a stateless query library or a code-only `gameFunction` package. Reloading replaces handlers. It never replays earlier calls or reverses their world effects. Replacement checks both
the old and new packages and the required dependents. Extra assets,
including images in a content folder, can require a restart even if the
manifest calls the image an icon. If you see `RestartRequired`, keep the
working set, check the whole selection and restart with verified packages.

On a dedicated server, a reload also requires an idle updater at startup
and through retirement. A pending update, rollback, interrupted transaction
or unreadable staging directory blocks it. Finish the normal recovery process
and start cleanly. Never delete probation or rollback files to force a reload.
Restoring a running set after a failed replacement does not repair the archives
on disk. Check those files before starting again.

When a required provider is missing, check where the failure happened.

* **First step.** If `kiln.Step()` reports a preflight refusal, keep the
  handle you received from `LoadLibraryPackage`. After adding Market,
  call `kiln.Reload(shop)` to request a fresh check of Shop.
* **After startup.** If `LoadLibraryPackage` throws `ModLoadException`
  because Shop needs Market, get the failed handle with `kiln.Mod("shop")`.
  Loading a compatible Market retries Shop if the same copy is still
  selected. Kiln skips a disabled folder or a displaced archive. Changing
  the mod ID or switching between required and optional also needs a fresh
  load. For a version mismatch, copy the compatible Market archive over
  `market.Folder` in this disposable harness and call `kiln.Reload(market)`.

The same Shop handle reports `IsLoaded` and clears `Error` after a successful
retry. Inspect `kiln.FindLogs("Shop quote = 100 gold", "shop")` after a few
steps to confirm that Shop used the provider.

To test a consumer before you have the provider DLL, create a separate SDK project like [MarketDouble](../../../managed/tests/LibraryFixtures/MarketDouble/MarketDouble.csproj). Give it the provider's `KilnModId`, set `Version` to the package version you want to simulate, and point `KilnLibraryTestContract` at the pinned public JSON. Leave out the manifest, dependencies and import items. The SDK checks the public member set and hashes, then generates the keys, manifest and a partial `Kiln.Contracts.ProviderDouble`. Build the project and pass its output directory to `LoadFolder`. Keep the real provider out of that harness.

Unconfigured queries reject the request. To supply answers, implement `partial void Configure()` in the [partial class](../../../managed/tests/LibraryFixtures/MarketDouble/MarketDouble.cs). The SDK defines the rule sources before calling `Configure`. Assign synchronous replies there and use the sources from inside a reply. The example starts with 50 gold, applies Guild's five-gold discount and publishes the final quote. [The test harness](../../../managed/tests/LibraryFixtures/DoubleHarness/Program.cs) checks both 45 gold and an explicit rejection with unchanged Shop and Guild archives.

The double accepts one role and models local queries, decisions, notices, modifiers and `gameFunction` originals. A double cannot verify a real game mapping, a peer or a world effect. It stays in a loose TestKit folder. The SDK blocks packaging and deployment, and the loader rejects a manually zipped double. Test again with the actual provider to verify its behavior.

[Offline profile review](library-install.md) covers selecting, confirming and recovering local packages. The portable JSON describes the contracts. Language adapters, coordinated runtime upgrades and mandatory peer admission require their own support checks. For EMF Lua, use [the explicit exports above](#publish-an-api-for-emf-lua). There is no automatic download or public C adapter.
