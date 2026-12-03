# Body placement residency

On verified dedicated server build 27054986, `movement_collider` at RVA `0x1006c0` sets the
character's `MovementCollider.isWorldColliderReady` at `0x100997`. It calls `0x179610` with the
current transform and the `VoxelWorld` singleton from the program's system-read list. The routine
requires two results.

- The stock `build/VoxelGridReady` at `0xa56800` uses `0x84b020` to find the covered terrain tile.
  The standard world has 80 × 80 tiles, each 128 m across, at terrain level 6. The routine reads
  the current-generation resource record and checks ready state 2 under a native read lock.
- The helper at `0x6713f0` tests a live mask for the 256 m scene chunk that contains the character.
  The stock ProgramRunner copies the mask pointer and dimensions out of its worker record
  at `0x64ef3a`. The lab observed 40 × 40 and the same mask in the live job and its server
  storage's worker records. Both stock routines can return true for out-of-range positions.

The placement service validates every scene chunk and terrain tile its requested volume touches.
It requires realm zero, the standard world origin and dimensions, half extents no larger than
8 m, and the same authoritative world and tick at both ends of the check. It expands the volume
by 1 cm before selecting cells so a conversion or a face on a border cannot omit a neighbor.
The resource read uses the engine's read-lock convention and makes one attempt per lock. An
unavailable page, missing handle, pending resource, changed identity, or lock conflict leaves
the result unconfirmed. Checks are read-only and driven by placement requests.

Residency establishes the cells available to the placement query. The native shape query must
independently account for resident collision shapes across the whole volume. A residency result
does not pin physics through another engine step or bind a rider to a realm.

What a shape registration proof would have to add, and why it is not qualified on this build, is in
[collider-registration.md](collider-registration.md).
