# A quote from a declared price

This is a fixture for an experimental C# host. The released loader cannot activate this contract. The script below uses disposable packages and a controlled registry stage. It never starts a game.

## Four independent mods

* **MarketPrices** is an alternative `market` package. Install just one Market. Its [manifest](../../../../schema/fixtures/libraries/data/market.json) keeps the public quote, modifier and final notice. It privately pins the percentage in [prices.json](registries/prices.json).
* **[Rates](../Rates/RatesMod.cs)** submits a reversible set named `starter` on its first authority tick. The existing declared registry service checks the caller, declaration, phase and merge permissions. A handle confirms submission. Another owner can override that edit.
* **[Shop](../Shop/ShopMod.cs)** still calls `Market.Api.Quote` with 100 gold. It has the original JSON reference and no dependency on Rates or the registry service.
* **[Guild](../Guild/GuildMod.cs)** applies a five-gold discount and listens for the final quote. The expected answer is 115 gold after the 120% price has been applied.

## Providing the quote

Declare a bounded integer in your own registry. Give the entry an explicit value. Under `libraries.numbers`, name a local authority query and pin the registry, entry, field, minimum version, bounds, default, operations and application phase. A version of 0.3.2 admits 0.3.4 and refuses 0.4.0. Adding an unused field leaves the input compatible.

Register the query during setup. The last argument of the handler is the applied integer. Consumers keep their existing generated call key.

```csharp
Context.Libraries.ProvideFromNumber(Market.Api.Quote, Quote);
```

For a required edit, declare the contributor as a direct dependency. Use an optional package dependency to keep unrelated features available when that contributor is absent. Name its key, the `set` operation and the proof you need. `accepted` requires that exact live owner's set to have composed. `effective` also requires its contribution to survive later edits.

| When the registry changes | When the new value is eligible |
| --- | --- |
| `now` | The next verified authority tick |
| `worldLoad` | The next proven authority world |
| `restart` | The next cold registry stage |

A changed value or proof closes old calls and queued work immediately. An identical price from a different writer still invalidates the old proof. Look for `requiredEdit` in the library report, check the contributor at the end of the chain and inspect later overrides in the registry conflict report. Reverting the override permits a fresh application. Updating the registry package requires a restart.

## Running the fixture

In the Kiln tree run this through the shared runner, with a fresh result directory.

```sh
/mnt/Dongus/kiln-wave/tools/run exec "$PWD" --need dotnet -- \
    bash -c 'bash managed/tests/LibraryFixtures/numbers.sh "$KILN_OUT/price-packages"'
```

The test builds the four packages separately. Rates uses the actual v1 service table. The fixture host reads applied values through an independent, private reader. It checks the SHA-256 of the bytes that entered composition against the admitted package. Even a change in whitespace requires a fresh match. Each query gets its own revision and can require a different contributor for the same field.

The tests simulate two hosted worlds, change the contributor instance and check a mismatched declaration. A separate Harbor registry supplies a signed credit and a fare with different application phases. Closing the stage retires every old reader, including one for a field that returns unchanged at the next start. No example grants a payment, a live client mapping or a game transport.
