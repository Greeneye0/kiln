# `mint` public API

Package `1.0.0` · contract format 1 · C# binding 1

This experimental C# API requires a qualified host. Check each language adapter separately.

Pin `mint.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `mint`
using a compatible package range such as `=1.0.0`. Declare each member you use
in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.
Use the full key in `OnLoad`. When the owner name is unambiguous, you can import
`Kiln.Contracts` and use the short name shown in each heading.

| Member | Kind | Version | Role | Units |
| --- | --- | --- | --- | --- |
| `mint:api.quote` | call | 1.0.0 | authority | `goldMinor` |

## `Mint.Api.Quote`

`mint:api.quote` · call 1.0.0 · query · `serverTick` · world scope

The input type is `(string @currency, long @amount)`. The output type is `long`.

Bind during setup and retain the binding. Call it on the indicated tick with the current world and a validated input.

```csharp
var binding = Context.Libraries.Bind(global::Kiln.Contracts.Mint.Api.Quote);
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "mint:api.quote",
  "input": {
    "fields": [
      {
        "name": "currency",
        "type": "contentId"
      },
      {
        "min": "0",
        "name": "amount",
        "type": "i64"
      }
    ]
  },
  "kind": "call",
  "major": 1,
  "output": {
    "min": "0",
    "type": "i64"
  },
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "goldMinor",
  "range": "=1.0.0"
}
```

Shape SHA-256 `2fb429fd0828fae6fcd6ad28b1cb60b71d534b862973581530e0b2e1e6f3ea11`

## Checking an update

Run `kiln library diff previous.contract.json mint.contract.json` before updating a pin.
A `RangeMismatch` means the selected provider or member is outside the requested versions.
For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.
For `StaleGeneration`, check the current world and binding before issuing another request.
A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.
