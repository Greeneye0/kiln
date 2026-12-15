# Community library qualification fixtures

These are developer fixtures. Keep the package and runtime gates closed for any unqualified operation. The fixed-input Market and Travel examples run locally. A price returned by Market never authorizes a purchase.

## Game function actions

The dedicated observation example is the only package-based function declaration in the prototype. Its public value is one copied unsigned integer. Its provider declares the observation and each direct subscriber declares its import. Neither requires a Native manifest flag. A typed query consumer needs only the query import. See [the observation examples](../../../mods/samples/Community/Observations/README.md).

The additional action tests use a host-private two-integer fixture, with an original action supplied by the test process. They do not provide a game mapping, public native table, code patch or installed mod entitlement. The dispatcher uses the existing function plans and owner fault handling. The original-call right is valid only on the winning override’s stack and thread. The host consumes it before entering the action. A handler that fails later cannot invoke the original again.

Each scoped pair reserves two leases. Publication records the exact matching before index for each cleanup. Unentered pairs skip cleanup. Entered pairs keep both leases across cancellation, close and unwind. The existing v1 owner-based reachability still applies to independent after handlers.

For the fixture only, a site accepts up to 256 before handlers, including paired entries. The next registration fails before ownership transfers. The invocation uses bounded stack storage. The Release allocation control runs the old path through 257 handlers and must detect its first heap allocation at 65. The test counts calls to the linked native allocation entry points after warmup. It makes no statement about managed allocations or a game session.

## Applied registry inputs

[MarketPrices and Rates](../../../mods/samples/Community/MarketPrices/README.md) demonstrate a price that needs an effective edit from a particular owner. The host checks the admitted declaration digest at attachment. A retained view checks its revision during admission, before returning a value and before delivering queued work. A change of editor can invalidate the revision even when the amount stays the same. The table is private to the fixture host. Existing declared-registry clients keep the v1 table and never see a reader handle.

[Mint and Amber](../../../mods/samples/Community/Mint/README.md) put the cold declaration in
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

[Orchard, Stall and Signs](../../../mods/samples/Community/Companions/README.md) use one explicit protocol. The agreement pins complete archive bytes, role, version and the local dependency closure. The client proves that its configured generations match the selected inventory. The authority reserves `kiln:libraries` before activating the declaring package. The reservation requires an explicitly refusing operator policy and a working hold-all gate. Closing the provider invalidates work and leaves the requirement in force. This transport requires a controlled gate and never activates on a normal server.

Each client hello has a fresh nonce and a commitment to protocol, package selection and shared output. A server challenge binds the connection to its own current generation and world. The client acknowledges the challenge and the resulting activation grant from received frames. Only the server's start frame opens client work. The per-peer deadline runs for at most 25 seconds from the initial hold. A released player cannot be held again. Hosted inventory is separate from permission to execute client code.

Every data frame carries the challenge, activation, direction, sequence and part information. Only ordered messages up to 4 KiB with at most 16 parts can enter the eight-message queue. Stale work is dropped before decoding, before invoking the local query and before publishing its result. A new declaration immediately closes the previous traffic. A proposed output change suppresses queries and waits for fresh acknowledgements before publication. An output used by other replication cannot switch this way.

A client report is a compatibility check. It cannot establish the trustworthiness of a player or grant authority. Keep validation on the server. No example exposes remote lookup by member name, execution of client-proposed results, automatic downloads or mutation of a saved world.
