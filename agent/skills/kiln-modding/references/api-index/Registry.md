# Registry (Kiln.Registry)

## Registry.GameFunctionConflictInfo `upcoming` — Plain-English description of an active override conflict in the `gameFunctions` registry.
- `GameFunctionConflictInfo(string FunctionId, string DisplayName, string Winner, IReadOnlyList<string> Losers, string Summary)`
- `DisplayName { get; init; } -> string` — Human-readable function name, never null or empty.
- `FunctionId { get; init; } -> string` — Canonical Kiln function identifier.
- `Losers { get; init; } -> IReadOnlyList<string>` — Owners of earlier overrides superseded by `Winner`.
- `Summary { get; init; } -> string` — Plain-English summary naming the function, winner, and overridden owners.
- `Winner { get; init; } -> string` — Owner of the effective (latest) override.

## Registry.GameFunctionStatus `upcoming` — Read-only status of a built-in or community game function visible to mods.
- `GameFunctionStatus(string Id, string DisplayName, string Stability, string Side, string State, string Capability, int SubscriberCount, int OverrideCount, int ConflictCount, bool Available)`
- `Available { get; init; } -> bool` — True when the function is resolved or hooked on this build.
- `Capability { get; init; } -> string` — Capability row gating this function, or empty if ungated.
- `ConflictCount { get; init; } -> int` — Recorded override conflict count.
- `DisplayName { get; init; } -> string` — Human-readable function name, never null or empty.
- `Id { get; init; } -> string` — Canonical function ID.
- `OverrideCount { get; init; } -> int` — Active override subscribers.
- `Side { get; init; } -> string` — Process side (`"server"`, `"client"`, or `"both"`).
- `Stability { get; init; } -> string` — Access tier.
- `State { get; init; } -> string` — Runtime state (`"unresolved"`, `"resolved"`, `"hooked"`, `"faulted"`, or `"unavailable"`).
- `SubscriberCount { get; init; } -> int` — Active hook registrations.

## Registry.GameFunctionsView `upcoming` — Read-only view of Kiln's `gameFunctions` registry (`Registries.GameFunctions`).
- `All() -> IReadOnlyList<Registry.GameFunctionStatus>` — Returns status snapshots for every `service`, `advanced`, and published community function in the registry.
- `Available { get; } -> bool` — True when `kiln.gate.functions` is available on this build (or faked in tests), or when at least one community...
- `Conflicts() -> IReadOnlyList<Registry.GameFunctionConflictInfo>` — Returns active override conflicts in plain English, omitting internal-tier functions and native details.
- `Find(string id) -> Registry.GameFunctionStatus?` — Looks up a `service`, `advanced`, or published community game function by its canonical Kiln id.
- `const Service = "kiln.gate.functions" -> string` — Native service name (`kiln.gate.functions`).

## Registry.Registries `upcoming` — Typed access to Kiln's registries: the game's data (items, recipes, loot, creatures, perks, skills, ...) as typed entries over Kiln-owned ids and field names, never...
- `static GameFunctions { get; } -> Registry.GameFunctionsView` — Read-only status and conflict view of Kiln's `gameFunctions` registry.
