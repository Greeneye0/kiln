# `orchard` public API

Package `1.0.0` · contract format 1 · C# binding 1

This experimental C# API requires a qualified host. Check each language adapter separately.

Pin `orchard.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `orchard`
using a compatible package range such as `=1.0.0`. Declare each member you use
in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.
Use the full key in `OnLoad`. When the owner name is unambiguous, you can import
`Kiln.Contracts` and use the short name shown in each heading.

| Member | Kind | Version | Role | Units |
| --- | --- | --- | --- | --- |
| `orchard:api.harvest` | gameFunction | 1.0.0 | authority | `fruit` |

## `Orchard.Api.Harvest`

`orchard:api.harvest` · gameFunction 1.0.0 · mutation · `serverTick` · world scope

The input type is `uint`. The output type is `uint`.

Kiln API `0.2.64` or later is required. The provider allows `after`, `before`, `call`, `cancel`, `edit`, `observe`, `override`.

Bind in `OnLoad` and keep the binding. On the declared tick, call `binding.TryCall(Context.Libraries.World, request)` and check `Succeeded` before reading `Value`.
`Before` handlers may pass, edit the request or cancel with a validated reply.
Register an override only if you intend to replace the action. The last eligible override wins and can call the original once.
This action can change game state. Call it only from a writable context. If the outcome is uncertain, check what happened before retrying.

Choose the lines your mod needs for `OnLoad`.

```csharp
var binding = Context.Libraries.Bind(global::Kiln.Contracts.Orchard.Api.Harvest);
Context.Libraries.Before(global::Kiln.Contracts.Orchard.Api.Harvest, _ => LibraryGameChange<uint, uint>.Pass());
Context.Libraries.Override(global::Kiln.Contracts.Orchard.Api.Harvest, (request, original) => original.Invoke(request));
Context.Libraries.After(global::Kiln.Contracts.Orchard.Api.Harvest, (_, _) => { });
Context.Libraries.Observe(global::Kiln.Contracts.Orchard.Api.Harvest, (_, _) => { });
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "mutation",
  "id": "orchard:api.harvest",
  "input": "u32",
  "kind": "gameFunction",
  "major": 1,
  "modes": [
    "after",
    "before",
    "call",
    "cancel",
    "edit",
    "observe",
    "override"
  ],
  "output": "u32",
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "fruit",
  "range": "=1.0.0"
}
```

Shape SHA-256 `b6701af9e19d8254c9b79f7180fc8872e19d363e29525ea4430a754f45237c78`

## Checking an update

Run `kiln library diff previous.contract.json orchard.contract.json` before updating a pin.
A `RangeMismatch` means the selected provider or member is outside the requested versions.
For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.
For `StaleGeneration`, check the current world and binding before issuing another request.
A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.
