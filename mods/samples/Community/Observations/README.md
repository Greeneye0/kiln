# One action and two independent observations

These projects run in Kiln's controlled server fixture. Ordinary Kiln builds refuse this experimental binding. There is no game signature or game installation in the example.

| Package | What the author supplies | Access |
| --- | --- | --- |
| Voyager | `voyager:api.depart` and a private descriptor | Native |
| Pioneer | `pioneer:api.leave` and an independent private descriptor | Native |
| Watcher | Two observations and the query `watcher:api.last` | Native |
| Pulse | A second observer using only Pioneer | Native |
| Guide | A call to Watcher's query | Ordinary |

The fixture verifies both descriptors separately and maps them to the same synthetic action. The public contract files contain only the members a consumer can request. The private descriptor files are under `schema/fixtures/libraries/observation`. Changing a private mapping leaves the public shape unchanged.

Watcher's setup connects the exact subscription to the query.

```csharp
var primary = Context.Libraries.Observe(Voyager.Api.Depart, Record, priority: 30);
Context.Libraries.Provide(Watcher.Api.Last, Last, primary);
```

Declare the relationship inside the provider's `libraries` object.

```json
"observations": { "api.last": "voyager:api.depart" }
```

Check `primary.Readiness` during a verified tick. `AcceptedPending` means the host owns the registration. `Ready` means the installation succeeded, even before the first departure. `Last` returns a value for the current world only. When the proof expires, the query refuses to run. The audit and Pulse can keep using Pioneer. A throwing observer disables that owner's observations at the same site before the disable notification.

For an input of 42 the action runs once. The example records `Watcher departure 42`, `Pulse departure 42` and `Watcher audit 42` at priorities 30, 20 and 10. Guide sees `Guide destination 42` on the next tick. Direct observers receive only the copied destination and cannot start tick-only work synchronously. Watcher uses `Post` for its next-tick message.

## Reproduce in an isolated checkout

Run `bash mods/samples/Community/Observations/pack.sh /absolute/new/output` through the project's build runner. It packs the consumers first and checks the regenerated references. The fixture runner `managed/tests/LibraryFixtures/observations.sh` also builds the host-only C++ adapter, two negative controls and the managed tests. It needs a .NET SDK, a C++20 compiler and the runner's disposable `KILN_OUT` directory.

The private adapter is limited to a copied unsigned 32-bit observation and a synthetic void action. It has no live hook, direct call, argument edit, cancellation, paired handler or public native service. Do not install the test packages in a player profile.
