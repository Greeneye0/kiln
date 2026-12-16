# Community library qualification fixtures

Use the [local packages](../../../mods/samples/Community/Local/README.md) to exercise the installed C# binding. The developer fixtures below also cover paths that have no installed grant. A price returned by Market never authorizes a purchase.

## Authoring and package checks

Give each shell fixture a fresh absolute output directory. Use the project runner and its disposable scratch space. These checks never require a player's profile, settings or save.

| Check | What to inspect |
| --- | --- |
| [Editable source](../../../managed/tests/LibraryFixtures/local-authoring.sh) | The SDK and API restore from a private feed. The source archive reproduces byte for byte. Build every group, compare the generated keys' pins with the published contracts and check the DLLs in each package. |
| [Packed SDK](../../../managed/tests/LibraryFixtures/PackedSdk/prove.sh) | Instantiate the provider template, compile its independent consumer and run the installed test kit with an isolated package cache. |
| [Checker distribution](../../../managed/tests/LibraryFixtures/local-checker.sh) | Check the Linux and Windows payloads. Use the Linux CLI with a real standalone checker archive and with a different build. Missing, damaged and mismatched components must block installation. |
| [Windows apphost](../../../managed/tests/LibraryFixtures/windows-checker.py) | Use `exec` with `--need windows` and `python -I managed/tests/LibraryFixtures/windows-checker.py`. This check creates its own scratch directory. Run the unpacked checker beside the Windows CLI, verify the Blocks, prices and Orchard selections, then remove each required service in turn and check that the bundle fails verification. |
| [All nine groups](../../../managed/tests/LibraryFixtures/local-selections.sh) | Append `--authored` to build the exported projects. Inspect dependency order, file digests, confirmation, unchanged reapplication and verification with the original archives hidden. |
| [Full source rehearsal](../../../managed/tests/LibraryFixtures/rehearse-authoring.sh) | Run `local-selections.sh` with a new absolute output directory and `--rehearse`. This adds disposable profile activation and runs the same exported packages through TestKit, applied registry and Blocks checks, the weather catalog dispatcher and the six Orchard packages. |
| [Game callback fixture](../../../managed/tests/Kiln.Host.Tests/LibraryEnginePackageTests.cs) | An independent provider binds the Orchard contract to a simulated game action. Verify that a mod call and a game callback run the same edits, cancellation and exactly one original when allowed. Check removal from both registries. This cannot establish that a mapping works on a live game build. |
| [Local host](../../../managed/tests/LibraryFixtures/local.sh), [applied edits](../../../managed/tests/LibraryFixtures/local-data.sh), [Blocks](../../../managed/tests/LibraryFixtures/local-blocks.sh) and [weather](../../../managed/tests/LibraryFixtures/local-weather.sh) | Exercise the corresponding packages in test hosts. Require the right side, matching evidence, current generation and successful withdrawal. Offline selection alone cannot show that an operation is active in a running world. |

## Catalog observation and separate action tests

The [dedicated weather example](../../../mods/samples/Community/Local/Skytime/gameFunctions.json) selects one catalog projection. The host checks the installed ABI, verified server build, operation availability, provider, owner, tick, world and subscription. The value is the signed 64-bit `now` argument copied on completion. No frame, original-call token or return slot crosses the C# boundary. The [bridge test](../../../managed/tests/LibraryFixtures/local-weather.sh) supplies a disposable environment and checks the real dispatcher with packed providers and consumers. It cannot establish that a particular live executable will produce samples. The [legacy observation tests](../../../mods/samples/Community/Observations/README.md) use a separate unsigned fixture.

The additional action tests use a host-private two-integer fixture, with an original action supplied by the test process. They do not provide a game mapping, public native table, code patch or installed mod entitlement. The dispatcher uses the existing function plans and owner fault handling. The original-call right is valid only on the winning override’s stack and thread. The host consumes it before entering the action. A handler that fails later cannot invoke the original again.

Each scoped pair reserves two leases. Publication records the exact matching before index for each cleanup. Unentered pairs skip cleanup. Entered pairs keep both leases across cancellation, close and unwind. The existing v1 owner-based reachability still applies to independent after handlers.

For the fixture only, a site accepts up to 256 before handlers, including paired entries. The next registration fails before ownership transfers. The invocation uses bounded stack storage. The Release allocation control runs the old path through 257 handlers and must detect its first heap allocation at 65. The test counts calls to the linked native allocation entry points after warmup. It makes no statement about managed allocations or a game session.

## Applied registry inputs

[MarketPrices and Rates](../../../mods/samples/Community/Local/MarketPrices/kiln.mod.json) demonstrate a price that needs an effective edit from a particular owner. The host checks the admitted declaration digest at attachment. A retained view checks its revision during admission, before returning a value and before delivering queued work. A change of editor can invalidate the revision even when the amount stays the same. The reader table is private to the managed host. Existing declared-registry clients keep the v1 table and never see a reader handle.

[Mint and Amber](../../../mods/samples/Community/Local/Mint/kiln.mod.json) put the cold declaration in
a separate JSON-only package. The provider names that direct dependency in its private
`dataPack` input. The host checks the archive, its selected location and the registry
bytes against the composition stage. Code cannot replace the selected data source in
the same process. Missing proof closes Mint's quote. The separate Market API remains
available. The caller gets a `dataPack` remedy and can see the dependency chain in the
last-start report. A restart is required to admit a changed pack.

## Save recovery

The private save fixture binds an owner and domain to one persistent world. It requires an explicitly new world with an empty store to create data. It never initializes on a missing row after a previous save. Reads and transitions verify the actual world header, confirmed manifest inventory and exact domain bytes. This proof belongs at an explicit recovery point off the serialization path.

1. Store an intent with the provider, domain, world, caller, player, transaction ID, canonical payload digest and proposed state. A permit works only on the tick thread, in its originating process and world epoch, while both original owners are active. Starting unload invalidates it even if an identical package immediately returns.
2. Confirm that intent in a matching world and sidecar before entering the action. Enter at most once. Loss of the permit does not recreate it.
3. Compare the entire domain history with independent evidence in the synthetic world file. If either owner left during the action, reconcile from that evidence without calling the action again. If a grant cannot be proved, retain the original bytes and intent. A later matching envelope alone cannot settle a quarantined operation.
4. Stage the receipt and new record together. Wait for a matching save before returning the receipt. A retry with a different identity or payload conflicts.

The fixture retains up to 128 receipts and refuses further grants. There is no eviction or transfer between worlds. It uses a disposable world marker, never a reader for a real game product. No paid action or public wallet API is available. A real adapter would need separate proof that its world evidence survives every supported save and recovery path.

## Paired query

This older test uses the name Orchard for an apple price service (`orchard:api.quote`).
The [local harvest example](community-libraries.md#try-the-chain-with-six-mods) uses
`orchard:api.harvest` and runs in one process. Use separate profiles for the two examples.

[Orchard, Stall and Signs](../../../mods/samples/Community/Companions/README.md) use one explicit protocol. The agreement pins complete archive bytes, role, version and the local dependency closure. The client proves that its configured generations match the selected inventory. The authority reserves `kiln:libraries` before activating the declaring package. The reservation requires an explicitly refusing operator policy and a working hold-all gate. Closing the provider invalidates work and leaves the requirement in force. This transport requires a controlled gate and never activates on a normal server.

Each client hello has a fresh nonce and a commitment to protocol, package selection and shared output. A server challenge binds the connection to its own current generation and world. The client acknowledges the challenge and the resulting activation grant from received frames. Only the server's start frame opens client work. The per-peer deadline runs for at most 25 seconds from the initial hold. A released player cannot be held again. Hosted inventory is separate from permission to execute client code.

Every data frame carries the challenge, activation, direction, sequence and part information. Only ordered messages up to 4 KiB with at most 16 parts can enter the eight-message queue. Stale work is dropped before decoding, before invoking the local query and before publishing its result. A new declaration immediately closes the previous traffic. A proposed output change suppresses queries and waits for fresh acknowledgements before publication. An output used by other replication cannot switch this way.

A client report is a compatibility check. It cannot establish the trustworthiness of a player or grant authority. Keep validation on the server. No example exposes remote lookup by member name, execution of client-proposed results, automatic downloads or mutation of a saved world.
