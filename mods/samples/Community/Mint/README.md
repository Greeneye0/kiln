# A currency declared in JSON

[Amber](../Amber/kiln.mod.json) supplies a [currency registry](../Amber/registries/currencies.json).
It has two archive entries and no code. [Mint](MintMod.cs) requires Amber and Market.
It provides `Mint.Api.Quote` and calls `Market.Api.Quote`. The two public names belong
to different mods. [Mint Shop](../MintShop/MintShopMod.cs) only imports
[Mint's public contract](../contracts/mint.contract.json).

Thirty amber coins at four gold each give 120 before discounts. Loyalty accepts orders
of 100 or more and deducts 12. Guild runs after Loyalty, deducts five and observes 103.
The normal Shop example still logs 85. Withdraw Loyalty and only Guild's deduction
remains. Mint Shop gets 115 and Shop gets 95 without reloading either provider.
Mint posts its confirmation for the next turn.
No money or inventory changes hands.

## Bind to a data pack

Start with [Mint's manifest](../../../../schema/fixtures/libraries/data/mint.json).
Declare Amber as a required dependency. Pin `dataPack`, registry, entry, field, compatible
version and the field rules under `libraries.numbers.api.quote`. The SDK pins this
private input to the provider assembly. Publish only the public contract for callers.

```csharp
_market = Context.Libraries.Bind(Market.Api.Quote);
Context.Libraries.ProvideFromNumber(Mint.Api.Quote, Quote);
```

Kiln supplies the applied rate as the second argument to `Quote` after it verifies
the selected package, the actual declaration that reached composition and the live
source generation. This form only accepts a server-only Gate 1 archive with one cold
registry. Use a fresh start to change its contents. A folder, a moved or repacked
archive, extra files and even a one-byte difference in the staged declaration cannot
supply the rate. A discarded stage also cancels queued confirmations. Recreating the
same value cannot revive a ticket from an old stage. For a live named edit see
[Market Prices](../MarketPrices/).

## Run the disposable example

Use the private `=0.2.63-libraries.1` test target with experimental diagnostic
`KILNX036` acknowledged. The [fixture script](../../../../managed/tests/LibraryFixtures/currencies.sh)
uses .NET 10, Python 3 and a Linux C++20 compiler. Run it through the shared wave
runner with `exec`, `--need dotnet` and a new directory under `KILN_OUT`.
It builds Mint Shop before Mint, compares the generated contract and documentation
to their checked-in copies, loads seven independent packages in dedicated and hosted
fixtures and checks their digests. No game installation is required.

Look for `Mint Shop estimated 103 gold for 30 amber coins` and
`Guild saw 103 gold`. If evidence is lost, inspect the `mint-shop > mint > amber`
chain in the last-start report, restore the matching Amber archive and restart.
