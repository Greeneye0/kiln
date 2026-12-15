# `clockbook` public API

Package `1.0.0` · contract format 1 · C# binding 1

This experimental C# API requires a qualified host. Check each language adapter separately.

Pin `clockbook.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `clockbook`
using a compatible package range such as `=1.0.0`. Declare each member you use
in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.
Use the full key in `OnLoad`. When the owner name is unambiguous, you can import
`Kiln.Contracts` and use the short name shown in each heading.

| Member | Kind | Version | Role | Units |
| --- | --- | --- | --- | --- |
| `clockbook:api.seconds` | call | 1.0.0 | client | `seconds` |

## `Clockbook.Api.Seconds`

`clockbook:api.seconds` · call 1.0.0 · query · `clientTick` · world scope

The input type is `uint`. The output type is `uint`.

Bind during setup and retain the binding. Call it on the indicated tick with the current world and a validated input.

```csharp
var binding = Context.Libraries.Bind(global::Kiln.Contracts.Clockbook.Api.Seconds);
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "clockbook:api.seconds",
  "input": "u32",
  "kind": "call",
  "major": 1,
  "output": "u32",
  "role": "client",
  "scope": "world",
  "thread": "clientTick",
  "units": "seconds",
  "range": "=1.0.0"
}
```

Shape SHA-256 `da7ede30784112cb342b6e2bb2fc6719b3c209db17ac5a3a0538aa842b481e23`

## Checking an update

Run `kiln library diff previous.contract.json clockbook.contract.json` before updating a pin.
A `RangeMismatch` means the selected provider or member is outside the requested versions.
For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.
For `StaleGeneration`, check the current world and binding before issuing another request.
A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.
