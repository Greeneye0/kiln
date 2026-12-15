# `wick` public API

Package `1.0.0` · contract format 1 · C# binding 1

This experimental C# API requires a qualified host. Check each language adapter separately.

Pin `wick.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `wick`
using a compatible package range such as `=1.0.0`. Declare each member you use
in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.
Use the full key in `OnLoad`. When the owner name is unambiguous, you can import
`Kiln.Contracts` and use the short name shown in each heading.

| Member | Kind | Version | Role | Units |
| --- | --- | --- | --- | --- |
| `wick:api.duration` | call | 1.0.0 | authority | `seconds` |

## `Wick.Api.Duration`

`wick:api.duration` · call 1.0.0 · query · `serverTick` · world scope

The input type is `int`. The output type is `int`.

Bind during setup and retain the binding. Call it on the indicated tick with the current world and a validated input.

```csharp
var binding = Context.Libraries.Bind(global::Kiln.Contracts.Wick.Api.Duration);
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "wick:api.duration",
  "input": {
    "max": "90",
    "min": "1",
    "type": "i32"
  },
  "kind": "call",
  "major": 1,
  "output": {
    "min": "1",
    "type": "i32"
  },
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "seconds",
  "range": "=1.0.0"
}
```

Shape SHA-256 `c1323dacd07aa91ea5d0ef6cf272254ee919948d4c552942a74765165e0f36c4`

## Checking an update

Run `kiln library diff previous.contract.json wick.contract.json` before updating a pin.
A `RangeMismatch` means the selected provider or member is outside the requested versions.
For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.
For `StaleGeneration`, check the current world and binding before issuing another request.
A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.
