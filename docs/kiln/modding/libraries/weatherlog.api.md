# `weatherlog` public API

Package `1.0.0` · contract format 1 · C# binding 1

This experimental C# API requires a qualified host. Check each language adapter separately.

Pin `weatherlog.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `weatherlog`
using a compatible package range such as `=1.0.0`. Declare each member you use
in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.
Use the full key in `OnLoad`. When the owner name is unambiguous, you can import
`Kiln.Contracts` and use the short name shown in each heading.

| Member | Kind | Version | Role | Units |
| --- | --- | --- | --- | --- |
| `weatherlog:api.last` | call | 1.0.0 | authority | `sampleTimestamp` |

## `Weatherlog.Api.Last`

`weatherlog:api.last` · call 1.0.0 · query · `serverTick` · world scope

The input type is `bool`. The output type is `long`.

Bind during setup and retain the binding. Call it on the indicated tick with the current world and a validated input.

```csharp
var binding = Context.Libraries.Bind(global::Kiln.Contracts.Weatherlog.Api.Last);
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "weatherlog:api.last",
  "input": "bool",
  "kind": "call",
  "major": 1,
  "output": "i64",
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "sampleTimestamp",
  "range": "=1.0.0"
}
```

Shape SHA-256 `766176d6b199ad4b23d54dc2a87d71443aaa18d0c7f64b4d895e24836fa61b74`

## Checking an update

Run `kiln library diff previous.contract.json weatherlog.contract.json` before updating a pin.
A `RangeMismatch` means the selected provider or member is outside the requested versions.
For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.
For `StaleGeneration`, check the current world and binding before issuing another request.
A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.
