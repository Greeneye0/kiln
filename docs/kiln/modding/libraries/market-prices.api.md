# `market` public API

Package `2.5.0` · contract format 1 · C# binding 1

This experimental C# API requires a qualified host. Check each language adapter separately.

Pin `market.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `market`
using a compatible package range such as `=2.5.0`. Declare each member you use
in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.
Use the full key in `OnLoad`. When the owner name is unambiguous, you can import
`Kiln.Contracts` and use the short name shown in each heading.

| Member | Kind | Version | Role | Units |
| --- | --- | --- | --- | --- |
| `market:api.discount` | modifier | 1.0.0 | authority | `goldMinor` |
| `market:api.quote` | call | 1.1.0 | authority | `goldMinor` |
| `market:api.quoted` | notice | 1.0.0 | authority | `goldMinor` |

## `Market.Api.Discount`

`market:api.discount` · modifier 1.0.0 · query · `serverTick` · world scope

The input type is `string`. The output type is `long`.

Each listener receives the subject, the original value and the current value. Passing keeps the current value.

```csharp
Context.Libraries.Subscribe(global::Kiln.Contracts.Market.Api.Discount, (_, _, _) => LibraryChange<long>.Pass());
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "market:api.discount",
  "input": "contentId",
  "kind": "modifier",
  "major": 1,
  "order": "points",
  "output": {
    "min": "0",
    "type": "i64"
  },
  "refusal": "stop",
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "goldMinor",
  "range": "=1.0.0"
}
```

Shape SHA-256 `51bdd4db57d6c4676b4abf8adb5200569e2e4d84dc63393372ba96bba619479f`

## `Market.Api.Quote`

`market:api.quote` · call 1.1.0 · query · `serverTick` · world scope

The input type is `(string @currency, long @amount)`. The output type is `long`.

Bind during setup and retain the binding. Call it on the indicated tick with the current world and a validated input.

```csharp
var binding = Context.Libraries.Bind(global::Kiln.Contracts.Market.Api.Quote);
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "market:api.quote",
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
  "range": "=1.1.0"
}
```

Shape SHA-256 `9330b038426010bad898e8a690b55227f39fd903d8cd65e040a55c678222ad9b`

## `Market.Api.Quoted`

`market:api.quoted` · notice 1.0.0 · query · `serverTick` · world scope

The input type is `long`.

Observe the final fact once. A notice cannot change a completed result.

```csharp
Context.Libraries.Subscribe(global::Kiln.Contracts.Market.Api.Quoted, value => { });
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "market:api.quoted",
  "input": {
    "min": "0",
    "type": "i64"
  },
  "kind": "notice",
  "major": 1,
  "order": "points",
  "phase": "final",
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "goldMinor",
  "range": "=1.0.0"
}
```

Shape SHA-256 `b56f90bcb7af74a03f8726096375b450e17f71f4a0c51f879ad814969f59e021`

## Checking an update

Run `kiln library diff previous.contract.json market.contract.json` before updating a pin.
A `RangeMismatch` means the selected provider or member is outside the requested versions.
For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.
For `StaleGeneration`, check the current world and binding before issuing another request.
A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.
