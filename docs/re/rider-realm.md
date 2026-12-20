# Rider collision and voxel query geometry

Dedicated server archive 27054986, executable SHA-256
`d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605`.
Addresses below are RVAs into that executable.

## The worker slots

The byte at job context offset `0xbb` is a worker cache index in this path. `queries/JobRealm`
(`0x664f20`) reads the byte. The voxel ray (`0x6b07c0`) reads the supplied index and uses
`VoxelGrid+0x1bf8` and stride `0x3870`. The initializer at `0x63419c` allocates or finds a cache row,
and `0x63421d` stores the same VoxelGrid address in the first word of each row. At `0x664a0d` the voxel-cell
reader dereferences that pointer. Its world bounds and chunk tables are properties of the common grid, while
the row holds its own last-cell state, chunk pin list, and requests for missing cells.

In the isolated server, all ten live cache rows pointed to the current `ecs::VoxelGrid` singleton.
The same rider’s `resolve_actor_collider` job moved among worker indices 3, 2, 0 and 5 on successive steps.
The stock `movement_collider` job used index 0 on the world thread for that rider. Two riders at different
terrain positions were also seen on the same actor collision worker in one step.

## The collider

The current stock actor resolver program (`0x90de0`) dispatches the actor step (`0x968d0`). Its overlap
and cast calls at `0x974de` and `0x9765c` reach the `ecs::ColliderSystem` physics pointer at offset
`0x1a0`. The complete collider volume path (`0x6450e0`) obtains the same singleton pointer and the same
physics object. The movement collider program (`0x1006c0`) uses the world’s voxel grid and passes its
scheduler index to the voxel-related path at `0x6622ec`.

## The recovery input

Server Pre can resolve a rider’s exact attachment key and verify both game program contracts, both world
singletons, and every live voxel cache row’s owner. The private table `kiln.internal.rider_realm` v1 then
publishes the world-thread query slot 0 for that rider and native step. The consuming worker compares the
world, entity, generation, player session, realm and step against that publication using lock-free load
operations. The window clock confines publication to authoritative Pre. The provider closes the book
in Post after the core drains native workers, and at the start of its world-stop callback. The consuming
worker also checks the live core's current server step and world generation, including a core tick fault
that suppresses the normal callbacks. Higher-level safety checks still require
current residency, complete geometry coverage, and a valid destination.

The observations and addresses above apply to build 27054986. The static qualification for
`world.rider_realm` in [rider-realm.json](../../sigdb/symbols/server.d/rider-realm.json) also covers
dedicated builds 27235125 and 27410843 and hosted client builds 27234833 and 27410447 with the same cache layout and program
contracts. A missing live row, a different backing grid, an unsupported game build, a stale rider key,
or an unmatched step leaves the route unavailable.
