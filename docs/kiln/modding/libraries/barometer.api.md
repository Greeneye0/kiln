# `barometer` public API

Package `1.0.0` · contract format 1 · C# binding 1

This experimental C# API requires a qualified host. Check each language adapter separately.

Pin `barometer.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `barometer`
using a compatible package range such as `=1.0.0`. Declare each member you use
in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.
Use the full key in `OnLoad`. When the owner name is unambiguous, you can import
`Kiln.Contracts` and use the short name shown in each heading.

| Member | Kind | Version | Role | Units |
| --- | --- | --- | --- | --- |
| `barometer:api.reading` | function | 1.0.0 | authority | `sampleTimestamp` |

## `Barometer.Api.Reading`

`barometer:api.reading` · function 1.0.0 · query · `serverTick` · world scope

The input type is `long`.

Dedicated server only. Copies a signed timestamp from the verified weather operation. The listener cannot change the call.

```csharp
Context.Libraries.Observe(global::Kiln.Contracts.Barometer.Api.Reading, value => { });
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "capabilities": [
    "weatherSample"
  ],
  "effect": "query",
  "id": "barometer:api.reading",
  "input": "i64",
  "kind": "function",
  "major": 1,
  "role": "authority",
  "scope": "world",
  "sides": [
    "server"
  ],
  "stage": "observe",
  "thread": "serverTick",
  "units": "sampleTimestamp",
  "range": "=1.0.0"
}
```

Shape SHA-256 `fc3470f76ccbc5694cc2195179b7bcb9a41a0daf95c5797196db9c3f90c14b74`

## Checking an update

Run `kiln library diff previous.contract.json barometer.contract.json` before updating a pin.
A `RangeMismatch` means the selected provider or member is outside the requested versions.
For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.
For `StaleGeneration`, check the current world and binding before issuing another request.
A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.
