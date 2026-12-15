# `skytime` public API

Package `1.0.0` · contract format 1 · C# binding 1

This experimental C# API requires a qualified host. Check each language adapter separately.

Pin `skytime.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `skytime`
using a compatible package range such as `=1.0.0`. Declare each member you use
in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.
Use the full key in `OnLoad`. When the owner name is unambiguous, you can import
`Kiln.Contracts` and use the short name shown in each heading.

| Member | Kind | Version | Role | Units |
| --- | --- | --- | --- | --- |
| `skytime:api.sample` | function | 1.0.0 | authority | `sampleTimestamp` |

## `Skytime.Api.Sample`

`skytime:api.sample` · function 1.0.0 · query · `serverTick` · world scope

The input type is `long`.

Dedicated server only. Copies a signed timestamp from the verified weather operation. The listener cannot change the call.

```csharp
Context.Libraries.Observe(global::Kiln.Contracts.Skytime.Api.Sample, value => { });
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "capabilities": [
    "weatherSample"
  ],
  "effect": "query",
  "id": "skytime:api.sample",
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

Shape SHA-256 `ce57d0fd75b4a7ac807e9edd9716fcdf84ad61953680fbbeb98a4fc9bae73cf0`

## Checking an update

Run `kiln library diff previous.contract.json skytime.contract.json` before updating a pin.
A `RangeMismatch` means the selected provider or member is outside the requested versions.
For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.
For `StaleGeneration`, check the current world and binding before issuing another request.
A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.
