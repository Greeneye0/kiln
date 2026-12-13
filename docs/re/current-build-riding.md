# Riding qualification for server 27054986 and client 27063612

The server observations below used dedicated server Steam build 27054986, executable SHA-256
`d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605`, and data version
`1313305|^/game38/branches/release_1.0|2026-12-01T08:26:27.186760Z`. The native runtime build was
`9ac714c1377fecc7468562bd5081befee48ab2c1`. It used a copy of the standard dedicated lab world, stock content and the
[qualification fixture](../../mods/tests/current-build-riding-test/CurrentBuildRidingTestMod.cs).

Client Steam build 27063612 has executable SHA-256
`20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d` and data version
`1314962|^/game38/branches/release_1.0|2026-12-01T14:55:24.056177Z`. All client statements here come from archived
binary and type records. The owner sessions cover client presentation and genuine joined input.

| Operation | Server 27054986 | Client 27063612 |
|---|---|---|
| Root attachment | Added and removed `EntityAttachment` on a transient stock creature carried by a stock tamed Snow Sabertooth. Parent traveled 2.8890 m in 30 samples with root error below 0.000001 m. | Static `server_entity_attachment` match at RVA 0x34d140. Presence in joined or prediction state is open. |
| Chest slot attachment | Added and removed `ServerSlotAttachment` on a separate transient stock creature after the reflected Chest slot became initialized. The parent traveled 3.7109 m and the child 6.7429 m in 30 samples. Maximum same-step error against the computed slot transform was below 0.000001 m. | Static slot compute match at RVA 0x328220. Render and prediction state are open. |
| Stock ground movement | The tamed Snow Sabertooth moved 3.4427 m in 35 fixture steps. The existing broker granted a drive lease and removed SteeringAgent. The command was written through ActorInput. | Static `steering_locomotion` match at RVA 0x3575f0. Owner sessions cover joined movement. |
| Jump | The archive contains `actor_jump` with MovementColliderConfig, ActorInput and Velocity. Eligibility, timing and actual jumps for the stock fixture remain open. | Same program contract. |
| Move axes, camera and held actions | A synthetic stick sample reached native ActorInput, then neutral after release. Camera and held Sprint and Sneak survived to the readback, and a second bot remained neutral. | Static input record match. Genuine joined keyboard, controller and freshness remain open. |
| Fall-event cancellation | The fixture canceled a 25.53 m fall on one mortal bot and kept 100 HP. The same drop on that bot after release took it to 0 HP. | Static combat fall hook target matches. |
| Carry fall-state maintenance | A gameplay-ready mortal bot with the historical Sitting flag followed the stock saber down 25.49 m through controlled waypoints. Four fall fields and velocity were maintained each step. HP stayed at 100, sampled velocity peaked at 1.250 m/s and the root relation was removed. | Static detection and infliction program contracts. |
| Animation sequence playback | The `actor_animation` program consumes ActorInput and writes the animation graph input with ActionSequenceRegistry. Sequence playback under L11 remains open here. | Same program contract. |
| Idle and moving graph states | The stock `locomotion_animation` program reads DynamicNetworkLocomotion and writes ServerAnimationGraphInput. Its static anchor is RVA 0x1da910. | Same contract and static anchor at RVA 0x43cfc0. Visible transitions require an owner session. |
| Flight velocity stores | On a stock Whitewing Vulture in the flight probe, neutral override rose 5.000 m and active override moved 10.401 m, with 30 hits on each appropriate store. Override removal restored zero motion on neutral input. | Both static sites match. Client prediction and rendering remain open. |

The measurements in the table can come from separate fixture runs. The reviewed fixture at `59c314e1` passed all seven
checks with stock server build 27054986. The separate fixture experiment at `8187fcbd` replaced the historical Sitting
write with the production `Player.HoldActions(PlayerActions.Movement)` gate from `bdfa7d3c`. A nonzero raw stick sample
remained readable and native ActorInput remained neutral. The bot followed a 25.50 m drop at 100 HP and the relation
was removed. Maximum sampled speed was 0.833 m/s and no rider fall event was canceled. This experiment exercised the
engine's root carry directly in the disposable lab. Admission and forced recovery still require the production safety
providers and their separate verification.

On the two builds above, `PlayerInput.fromClient` starts at +0x8, camera orientation is at +0x40, movementStick at +0x2c0,
mask at +0x3b0 and digitalInput at +0x3b8. The mask and digitalInput offsets are each eight bytes later than on the
[research builds](mounts.md). `PlayerInputType` maps Evade 31, Jump 32, Glider 37, Sprint 54 and Sneak 56. Server
`rules/input.mask` captures +0x3b0 from the code. A synthetic readback does not establish per-connection sample age.

The server root update at RVA 0x10a910 copies all 56 bytes of the target transform. Its offset helper at 0x6054b0
rotates the local metre offset with the target quaternion and adds the world metre offset through 0x606170. Scale is
inherited through the transform copy. The positional helpers leave scale alone and do not multiply the metre offset
by that scale. This static reading of the code is separate from the unscaled server experiment.

The [flight fragment](../../sigdb/symbols/server.d/creature-flight.json) scopes the active and neutral store sites to
the flying helper. Both copy the register values X/Y from XMM6 and Z from EBX to a write-enabled Velocity record.
The iterator layout captures agree for the Flying template (+0x8), DynamicFlying (+0xc8) and Velocity write record
(+0x158, independently captured at both sites).

| Side | Flying step RVA | Active store RVA | Neutral store RVA | Write-record RVA |
|---|---:|---:|---:|---:|
| Dedicated server 27054986 | 0x1d4870 | 0x1d53fc | 0x1d52fa | 0xe4990 |
| Client 27063612 | 0x436f40 | 0x437acc | 0x4379ca | 0x327bd0 |

The [signature test](../../tools/sigport/tests/test_creature_flight.py) matches both original executables, checks the
common record activation call and removes each mapping independently on an in-memory copy. The other mapping remains
resolvable and the paired mapping capability turns off. Runtime control depends separately on a current lease, body
identity and current state. `creature_flight.velocity_stores` reports static mapping availability.

In the missing-mapping server run, deleting the active store definition made the paired flight mapping unavailable.
Synthetic input, the ground broker, creature root and Chest slot following, and the ordinary scoped fall test still
worked. The ready and Sitting conditions in the mortal fixture are lab inputs. The joined controls, production seat
admission and bounded recovery are separate release requirements. The [production guard check](rider-fall.md) covers
live/native fall infliction.
