# Simulating adoption with a forwarding package

This is a controlled F04 and I04 scenario. It is not a Kiln release or a production alias list.
Use the [proof script](prove.sh) with a fresh absolute output path. It needs .NET 10 and the native test compiler on a Linux wave runner. It never uses a game binary or a save. Keep it separate from the normal Voyager example, which deliberately uses the same package ID.

The script builds both Pilot clients before any of the three providers. Pilot 1.0.0 uses the [original public reference](voyager.contract.json). It calls a capability predicate, looks up a private ferry gate and observes departures. The old binary never receives a reference to the new provider.

| Installed alongside Pilot 1.0.0 | Result in the simulated newer host |
| --- | --- |
| Reviewed Voyager 1.1.0 | Returns the capability flags and gate 3. Both the core and the old observer see departure 12 through one site. |
| Nothing | Missing required package. A core action can still run. |
| Voyager 1.1.1 without the gate service | Missing `voyager:api.gate`. The alias cannot create the gate list. |
| Reviewed Voyager 1.1.0 again | Same Pilot bytes work again. Another call after unloading reaches only the core. |

The [test host](../../Kiln.Host.Tests/LibraryAdoptionTests.cs) owns two terminal mappings. The first supplies
a fixture-only core observer and a separately proven forwarding claim on the same native dispatcher.
The second forwards the old availability predicate to the existing `Capabilities.Is` call.
The old and forwarding pins must match exactly. Duplicate sources, non-core destinations, cycles,
changed shapes and unapproved revisions are negative controls. No ordinary package can submit a mapping.
The earlier mapping-repair scenario lives in [LibraryPhysicalTests](../../Kiln.Host.Tests/LibraryPhysicalTests.cs).

Pilot 2.0.0 deliberately drops both the gate lookup and the observer. It uses the existing core
predicate directly, with no library dependency, CLR reference to Voyager or advanced permission.
Neither fixture stores content or persistent state. A real promotion would also need to account
for every saved reference and every dependent package before removing the forwarder.
