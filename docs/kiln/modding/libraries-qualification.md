# Community library qualification fixtures

These are developer fixtures. Keep the package and runtime gates closed for any unqualified operation. The fixed-input Market and Travel examples need no advanced rights. In particular, a price returned by Market never authorizes a purchase.

## Advanced actions

The dedicated observation example is the only package-based function declaration in the prototype. Its public value is one copied unsigned integer. Its provider and each direct advanced subscriber opt in to the existing Native tier. A typed query consumer needs only the query import. See [the observation examples](../../../mods/samples/Community/Observations/README.md).

The additional action tests use a host-private two-integer fixture, with an original action supplied by the test process. They do not provide a game mapping, public native table, code patch or installed mod entitlement. The dispatcher uses the existing function plans and owner fault handling. The original-call right is valid only on the winning override’s stack and thread. The host consumes it before entering the action. A handler that fails later cannot invoke the original again.

Each scoped pair reserves two leases. Publication records the exact matching before index for each cleanup. Unentered pairs skip cleanup. Entered pairs keep both leases across cancellation, close and unwind. The existing v1 owner-based reachability still applies to independent after handlers.

For the fixture only, a site accepts up to 256 before handlers, including paired entries. The next registration fails before ownership transfers. The invocation uses bounded stack storage. The Release allocation control runs the old path through 257 handlers and must detect its first heap allocation at 65. The test counts calls to the linked native allocation entry points after warmup. It makes no statement about managed allocations or a game session.

## Save recovery

The private save fixture binds an owner and domain to one persistent world. It requires an explicitly new world with an empty store to create data. It never initializes on a missing row after a previous save. Reads and transitions verify the actual world header, confirmed manifest inventory and exact domain bytes. This proof belongs at an explicit recovery point off the serialization path.

1. Store an intent with the provider, domain, world, caller, player, transaction ID, canonical payload digest and proposed state. A permit exists only in its originating process and world epoch.
2. Confirm that intent in a matching world and sidecar before entering the action. Enter at most once. Loss of the permit does not recreate it.
3. Compare the entire domain history with independent evidence in the synthetic world file. If a grant cannot be proved, retain the original bytes and intent. A later matching envelope alone cannot settle a quarantined operation.
4. Stage the receipt and new record together. Wait for a matching save before returning the receipt. A retry with a different identity or payload conflicts.

The fixture retains up to 128 receipts and refuses further grants. There is no eviction or transfer between worlds. It uses a disposable world marker, never a reader for a real game product. No paid action or public wallet API is available. A real adapter would need separate proof that its world evidence survives every supported save and recovery path.
