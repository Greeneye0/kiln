# `travel` public API

Package `1.0.0` · contract format 1 · C# binding 1

This experimental C# API requires a qualified host. Check each language adapter separately.

Pin `travel.contract.json` with a `KilnLibraryReference` item. Add a direct dependency on `travel`
using a compatible package range such as `=1.0.0`. Declare each member you use
in `libraries.uses`. The examples below pin exact member versions. Add `using Kiln;`.
Use the full key in `OnLoad`. When the owner name is unambiguous, you can import
`Kiln.Contracts` and use the short name shown in each heading.

| Member | Kind | Version | Role | Units |
| --- | --- | --- | --- | --- |
| `travel:api.arrived` | notice | 1.0.0 | authority | `destination` |
| `travel:api.board` | decision | 1.0.0 | authority | `eligible` |
| `travel:api.canBoard` | call | 1.0.0 | authority | `eligible` |
| `travel:api.mountPrerequisites` | call | 1.0.0 | authority | `capabilities` |

## `Travel.Api.Arrived`

`travel:api.arrived` · notice 1.0.0 · query · `serverTick` · world scope

The input type is `string`.

Observe the final fact once. A notice cannot change a completed result.

```csharp
Context.Libraries.Subscribe(global::Kiln.Contracts.Travel.Api.Arrived, value => { });
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "travel:api.arrived",
  "input": "contentId",
  "kind": "notice",
  "major": 1,
  "order": "points",
  "phase": "final",
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "destination",
  "range": "=1.0.0"
}
```

Shape SHA-256 `bc31305f160f96f0a9d1f9d7caee072d21597481fbe4957ef2b67000459c03c4`

## `Travel.Api.Board`

`travel:api.board` · decision 1.0.0 · query · `serverTick` · world scope

The input type is `string`.

The first decisive vote wins. All pass means `allow`. A voter fault produces `deny`.

```csharp
Context.Libraries.Subscribe(global::Kiln.Contracts.Travel.Api.Board, _ => LibraryVote.Pass);
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "default": "allow",
  "effect": "query",
  "fault": "deny",
  "id": "travel:api.board",
  "input": "playerKey",
  "kind": "decision",
  "major": 1,
  "order": "points",
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "eligible",
  "range": "=1.0.0"
}
```

Shape SHA-256 `cee491e9732cef9f956c96df1de89503fd0e1edb79626c2a2a9e92a227443ea5`

## `Travel.Api.CanBoard`

`travel:api.canBoard` · call 1.0.0 · query · `serverTick` · world scope

The input type is `string`. The output type is `bool`.

Bind during setup and retain the binding. Call it on the indicated tick with the current world and a validated input.

```csharp
var binding = Context.Libraries.Bind(global::Kiln.Contracts.Travel.Api.CanBoard);
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "travel:api.canBoard",
  "input": "playerKey",
  "kind": "call",
  "major": 1,
  "output": "bool",
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "eligible",
  "range": "=1.0.0"
}
```

Shape SHA-256 `fba30a99e469c6eba00eae2e95ee96546e676aa074c138d174b2d0a021c16b7d`

## `Travel.Api.MountPrerequisites`

`travel:api.mountPrerequisites` · call 1.0.0 · query · `serverTick` · world scope

The input type is `string`. The output type is `(bool @root, bool @ground)`.

Bind during setup and retain the binding. Call it on the indicated tick with the current world and a validated input.

```csharp
var binding = Context.Libraries.Bind(global::Kiln.Contracts.Travel.Api.MountPrerequisites);
```

Add this object to the consumer’s `libraries.uses` array.

```json
{
  "effect": "query",
  "id": "travel:api.mountPrerequisites",
  "input": "contentId",
  "kind": "call",
  "major": 1,
  "output": {
    "fields": [
      {
        "name": "root",
        "type": "bool"
      },
      {
        "name": "ground",
        "type": "bool"
      }
    ]
  },
  "role": "authority",
  "scope": "world",
  "thread": "serverTick",
  "units": "capabilities",
  "range": "=1.0.0"
}
```

Shape SHA-256 `1d29c12b77870ca1193ab66d4b35a1aa9d1c879f2e6b91be762012108ebb26a4`

## Checking an update

Run `kiln library diff previous.contract.json travel.contract.json` before updating a pin.
A `RangeMismatch` means the selected provider or member is outside the requested versions.
For `ContractMismatch`, compare the reported field with the public shape, then rebuild against a compatible contract.
For `StaleGeneration`, check the current world and binding before issuing another request.
A `ProviderFault` can leave the effect uncertain. Inspect the provider diagnostics before taking further action.
