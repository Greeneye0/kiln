# Community library contracts

The C# binding uses format 1, binding 1 and the mod API floor `0.2.63`. Declaring or importing a [`gameFunction`](community-libraries.md#share-a-game-function) requires `0.2.64`. The package, compiled assembly and installed host must agree. The exact constraint `=0.2.63-libraries.1` names the older test host only. Rebuild the project for the installed SDK without changing the package's Gate generation. Use one copy per ID.

The [installed examples](../../../mods/samples/Community/Local/README.md) use ordinary manifests. The [contract vectors](../../../schema/fixtures/libraries/) also cover the older binding. The public ID is the admitted package ID, a colon and a case-sensitive local name with at least two lower-camel segments. The package resolver supplies the owner. A C# namespace is just a spelling aid.

| Example | Role, scope and phase | Contract |
|---|---|---|
| Market 2.3.1 | Authority, current world, server tick | Shop asks `market:api.quote` 1.1.0 for a price in integer gold minor units. Loyalty subscribes to `api.discount` 1.0.0. Each listener to `api.quoted` 1.0.0 sees the final price. No debits. |
| Travel 1.0.0 | Authority, current world, server tick | `travel:api.mountPrerequisites` reads two capabilities. `api.canBoard` queries eligibility. `api.board` takes the first decisive vote, defaults to allow and fails closed. Mandatory checks still apply. `api.arrived` is a final fact. No riding capability is implied. |
| Clockbook 1.0.0 | Client, current world, client tick | `clockbook:api.seconds` converts the supplied clock reading without crossing the network. |
| Skytime 1.0.0 | Dedicated server, qualified observation | `skytime:api.sample` publishes the signed `now` timestamp of the existing `weather.sampleAt` catalog operation. Only a current, admitted subscription can receive it. |
| Mint 1.0.0 | Authority, applied number | `mint:api.quote` uses the selected Amber schema and the current registry revision before consulting Market. |
| Orchard 1.0.0 | Authority, world tick | `orchard:api.harvest` accepts a count and returns a yield. Its declared modes let another package call, edit, cancel, override or observe it. |
| Voyager 1.0.0 | Game function, dedicated server fixture only | `voyager:api.depart` describes a copied observation. Only a qualified mapping and subscription can supply it. Retain ordinary queries if the optional observation is unavailable. |

A hosting client runs authority work on its hosted server tick. A joined client has no authority grant. A client binding needs an independent client callback, including while hosting. Menu, boot, GameStart, compilation, arbitrary tasks, render, raw hooks, replayed public events and unaudited continuations cannot initiate a world action. A fresh host entry is necessary after stop, identity loss or replacement. Local contracts do not imply RPC.

## Compatibility

Package and member ranges use Kiln's existing version rules independently. A local user declares a direct dependency and pins each used member by ID, major, range, kind and complete shape. Absence of an optional provider leaves a reason. Its installed package must still meet its range. Use an adapter if an integration needs an optional provider's CLR types. Never reference such types from a base assembly, even inside a method body. Kiln's own services are not providers: a contract mod may [refer to all of them](community-libraries.md#what-your-dll-may-use) from Kiln 0.2.0-dev.33.27.

* A mapping-only fix in 2.3.2 leaves the quote and consumer bytes unchanged.
* A new independent member in 2.4.0 can coexist with an unchanged quote. A consumer accepting 1.x can use 1.2.0 with the same shape.
* Changing gold to silver, output bounds, field order, nullability, enum values, order policy, effects, role, threading or failures is a breaking change even with an unchanged signature. Publish a new major or use a new name to keep both. A maintainer must also attest the semantics.
* Contract identity excludes private mappings, package versions, local handles and display strings. The [byte fixture](../../../schema/fixtures/libraries/contract-cases.json) fixes compact UTF-8, no BOM, ASCII keys in ordinal order, ordered arrays and normalized decimal strings for integer bounds. Include the qualified ID and major. Compare the description after a SHA-256 match.

## Failure vocabulary

| Outcome | Codes and action |
|---|---|
| Resolution refused | MissingDependency, RangeMismatch, ContractMismatch or AmbiguousExport. Pick one compatible source and rebuild the affected integration if necessary. |
| Never entered | Pending, UnauthorizedOrigin, EffectViolation, WrongRole, WrongThread, StaleGeneration, Unavailable, Reentrant, DepthExceeded or InvalidRequest. Fix the request, wait for readiness or obtain a fresh world binding at a verified entry. |
| Completed | Success or Rejected. A domain refusal is an answer. A monitor cannot undo it. |
| Provider entered without a usable answer | InvalidResponse or ProviderFault. Retire that endpoint for the generation. Treat any effect as uncertain. Never automatically replay. |

A modifier passes, replaces with a valid value or refuses. Skip and disable broken links. A faulted voter supplies its declared fault outcome each time it is reached until removed. Observe a completed fact once per reached listener. Order by Points constraints, then ascending priority, ordinal owner and serial. Diagnose a cycle and use that base order. Do not use dependency order to decide votes.

## Qualification before public use

Freeze the workload before taking measurements. Compare alternating matched release builds on identical runner classes with at least ten pairs, median and p95, preserving raw samples and variance. An unresolved interval across a 5% slowdown leaves the path unqualified. Measure empty startup and 1, 10 and 100 providers, bytes allocated, resident memory, slots, cold binding, cached calls, fan-out at 0, 1, 8 and 32, unload and rollback separately. Compare managed dispatch against Points with identical handlers. For native dispatch also use 1, 2, 4, 8 and 16 threads on shared and distinct sites. Require zero normal hot allocations and no new slots on compatible reload. Validate the allocation detector on legacy cancellation at 63, 64, 65 and maximum handlers. A failure blocks that mode.

Qualify each catalog projection separately. A read-only observation grants no call or mutation. Durable receipts, mandatory peers, coordinated updates, adoption and language adapters have separate requirements. A world file or an Exact sidecar envelope alone cannot confirm a transaction. Release also needs off-thread drain and collection evidence, existing regression suites, integration and independent review.
