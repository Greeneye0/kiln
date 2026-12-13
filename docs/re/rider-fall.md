# Server-world rider fall protection

`kiln.internal.rider_fall` gives the recovery service a core-owned handle for an exact server-world session, entity
generation and player session. The handle spans both attachment and recovery. Recovery releases it after its bounded
handoff, loss of the old player session or world shutdown. A released or expired handle carries no write authority.

On the target dedicated build, the world service resolves the named fall-state and Velocity fields, requires the
installed fall-damage interception, and maintains those fields before simulation. The infliction hook also checks
the exact fall record armed for the current world and step before settling a positive fall percentage. The guard leaves
Gravity, MovementCollider configuration and ordinary hit processing alone.

The private table is separate from mortal attachment admission. Admission still requires qualified placement and a
bounded recovery route. A fault in the world, record or session check does not authorize an operation on a replacement
body. The server world requires exact qualification on dedicated 27054986 or 27235125 or hosted 27234833. Hosted prediction and visible behavior remain
open.

Build and run `rider_fall_test.cpp` for the session, generation, step and release checks. The explicit
`kiln-rider-fall-lab` CMake target stages separately from shipping service DLLs. It tests the production table with the
`Rider Fall Fixture` bot placed in the documented stock lab's 25 m test column.

The dedicated fixture acquired protection on a generation-zero player and refused stale generation and player-session
keys. A synthetic lethal percentage at the real fall-infliction check was settled before health changed. The engine
confirmed that the fixture's ordinary hit reduced HP while protection was active. After release the same native
infliction check observed an ordinary 25.54 m fall with a damage fraction of 1.000. Health dropped from 93 to 0 that
step. A separate stock-carry fixture measures descent and per-step rider state maintenance.
