# Blocks (Kiln.Blocks): npc, part 1 of 2

## AIs — The game's AI tunings.
- `static readonly Companion -> AIBlock` `0.2.30` — A companion that fights at your side: the game's own player-ally fighter (the necromancy gem's skeleton, 20 m sight...
- `static readonly Heavy -> AIBlock` — A heavy fighter: the Vukah's AI that holds its ground: it chases no farther than 40 m from its home (`AIBlock.Leash`).
- `static readonly Scavenger -> AIBlock` — The scavenger melee fighter.
- `static readonly Still -> AIBlock` — One that stands where it is put and never starts a fight: guards, townsfolk.
- `static readonly Vukah -> AIBlock` — The Vukah: a melee fighter that sees 18 m by day (11 m at night) and keeps its distance while it waits.

## AnimationBlock — How a body moves: the clips of a glTF, which of them the engine's states play, your own states, and what plays over them.
- `Clips { get; init; } -> string?` — The glTF file of the mod (its path in the mod's folder): its armature is the skeleton, its animations the clips.
- `Dead { get; init; } -> Clip?` — Plays when it dies, and holds its last frame.
- `Fall { get; init; } -> Clip?` — The clip the engine's Fall state plays.
- `Feet { get; init; } -> FeetBlock?` `0.2.74` — The game's own foot solver under the creature: its feet stand on the ground that is there (since 0.2.0-dev.33.28).
- `FlightRoles { get; init; } -> FlightRolesBlock?` `0.2.58` — Optional authored flight animation roles.
- `Gaits { get; init; } -> IReadOnlyList<AnimationGaitBlock>?` `0.2.58` — Optional speed thresholds, slowest gait first, for a driven creature on this authored graph.
- `Hit { get; init; } -> Clip?` — Plays over everything when it is hit (the engine's hit overlay).
- `Idle { get; init; } -> Clip?` — The clip the engine's Idle state plays.
- `IdleCombat { get; init; } -> Clip?` — The clip the engine's IdleCombat state plays.
- `IdleSneak { get; init; } -> Clip?` — The clip the engine's IdleSneak state plays.
- `Key { get; init; } -> string` — How JSON names a premade.
- `Layers { get; init; } -> IReadOnlyList<LayerBlock>?` — More animations over the states.
- `Like { get; init; } -> string?` — In JSON, the premade this one starts from.
- `Retarget { get; init; } -> RetargetBlock?` — The clips are authored on a rig of their own: play them on `AnimationBlock.Skeleton`, a body's, by pairing joints...
- `Run { get; init; } -> Clip?` — The clip the engine's Run state plays.
- `Skeleton { get; init; } -> string?` — The skeleton's name: the file's name without its extension when left out.
- `Sneak { get; init; } -> Clip?` — The clip the engine's Sneak state plays.
- `Sprint { get; init; } -> Clip?` — The clip the engine's Sprint state plays.
- `Stagger { get; init; } -> Clip?` — What a hit reaction, a stun or a parry plays over the whole body: the base creature's hit sequences play it.
- `States { get; init; } -> IDictionary<AnimState, Clip>` — States of your own: what attacks, rules and sequences play by name.
- `Stun { get; init; } -> Clip?` — The clip the engine's Stun state plays.
- `Template { get; init; } -> string?` — A game creature whose graph this is (the premades).
- `Walk { get; init; } -> Clip?` — The clip the engine's Walk state plays.

## AnimationGaitBlock `0.2.58` — A gait on an authored animation graph, selected from measured horizontal speed.
- `AnimationGaitBlock(string State, double EnterAt, double LeaveBelow)`
- `EnterAt { get; init; } -> double` — Select this gait at this speed or faster, in metres per second.
- `LeaveBelow { get; init; } -> double` — On a decrease, leave this gait below this speed in metres per second.
- `State { get; init; } -> string` — The case-sensitive state name on the cooked graph.

## Animations — The game's graphs, as animations to give a creature of that body.
- `static readonly Fisher -> AnimationBlock` — The game's fisher trader animation graph.
- `static readonly Scavenger -> AnimationBlock` — The game's scavenger animation graph (the scavenger melee creature's).
- `static readonly Villager -> AnimationBlock` — A villager's graph: the fisher trader's.
- `static readonly Vukah -> AnimationBlock` — The game's Vukah animation graph (the Vukah melee creature's).

## AnimState — A state of an animation graph: what a sequence, an attack or the AI names to make a body play something.
- `AnimState(string name)` — A state of this mod's animation by its name, or the engine's (`"Idle"`), or one of the game's graphs...
- `static Dead { get; } -> AnimState` — The engine's dead state.
- `Equals(AnimState? other) -> bool` — True when both are the same state.
- `static Fall { get; } -> AnimState` — The engine's fall state.
- `static Game(Guid id) -> AnimState` — A state of one of the game's graphs, by the GUID its sequences name.
- `static Idle { get; } -> AnimState` — The engine's idle state: standing still.
- `static IdleCombat { get; } -> AnimState` — The engine's idle state in combat.
- `static IdleSneak { get; } -> AnimState` — The engine's idle state while sneaking.
- `static implicit operator AnimState(string name) -> AnimState` — A state by its name: the same as `new AnimState(name)`.
- `Name { get; } -> string` — What it was given as: a name, an engine state's name, a GUID or an id.
- `static Run { get; } -> AnimState` — The engine's run state.
- `static Sneak { get; } -> AnimState` — The engine's sneak state.
- `static Sprint { get; } -> AnimState` — The engine's sprint state.
- `static Stun { get; } -> AnimState` — The engine's stun state.
- `static Walk { get; } -> AnimState` — The engine's walk state.

## AttackBlock — One attack: the state it plays, how near it has to be, how often, and what its hit does.
- `Angle { get; init; } -> double` — The hit cone's whole aperture in degrees: more than 0 and at most 360.
- `Chance { get; init; } -> double?` — 0..1: how often it is chosen when it could be.
- `Cooldown { get; init; } -> double?` — Seconds after any attack of the creature before this one is chosen again.
- `Delivery { get; init; } -> IDeliveryBlock?` — A ranged attack: what leaves at `AttackBlock.HitAt`, as a spell's delivery.
- `HitAt { get; init; } -> double` — Seconds into it that the hit happens.
- `Length { get; init; } -> double?` — Seconds it lasts.
- `MinRange { get; init; } -> double?` — The shortest.
- `Name { get; init; } -> string?` — What rules, `PickAttack` and `Act.Attack` call it.
- `OnHit { get; init; } -> IReadOnlyList<EffectRef>?` — What a hit does, to everything in front within `AttackBlock.Range`.
- `Plays { get; init; } -> AnimState?` — The state it plays: one the animation has.
- `Range { get; init; } -> double` — The longest distance to its target it starts from.
- `Sequence { get; init; } -> Guid?` — A game sequence this attack plays as it is, on a game body: its GUID.
- `Style { get; init; } -> IReadOnlyList<AttackStyle>?` — When the game considers it.

## AttackStyle — When the game considers an attack (`keen::enemy01::AttackStyle`).
enum: Normal, Retaliate, CounterAttack, StunBreak, Special, Initiate, InitiateFollowUp, IgnoreThreat, Flanking

## BehaviourBlock — What a creature does: attacks and rules, on top of the game's combat AI (blocking, flanking, hit reactions stay).
- `Attacks { get; init; } -> IReadOnlyList<PartRef<AttackBlock>>?` — The attacks, each a block or the name of one defined once.
- `Brain { get; init; } -> Func<NpcBrain>?` — Your code drives it instead of the game's AI: a new `NpcBrain` for each creature.
- `BrainName { get; init; } -> string?` — In JSON: a brain registered by name with `Blocks.Brain`.
- `Key { get; init; } -> string` — How JSON names a premade.
- `Like { get; init; } -> string?` — In JSON, the premade this one starts from.
- `Perception { get; init; } -> NpcPerceptionPolicy` `0.2.3` — How the brain sees: distance and faction (the default), or also voxel line of sight.
- `Phases { get; init; } -> IReadOnlyList<string>?` — The phases its rules name.
- `PickAttack { get; init; } -> Func<NpcView, string?>?` — Decides the attack each time it would choose, on the tick thread: an attack's name, or null for the game's choice.
- `PickAttackName { get; init; } -> string?` — In JSON: an attack picker registered by name with `Blocks.AttackPicker`.
- `PickEvery { get; init; } -> double?` — Seconds between the decisions of `BehaviourBlock.PickAttack` and of the AI's target picker, more than 0 and at most 60.
- `Rules { get; init; } -> IReadOnlyList<PartRef<RuleBlock>>?` — The rules, each a block or the name of one defined once.
- `Template { get; init; } -> string?` — Keeps this game creature's attacks and rules; the block's come after them.

## Behaviours — The game's behaviours.
- `static readonly None -> BehaviourBlock` — Nothing of its own: no attacks, no rules.
- `static readonly ScavengerMelee -> BehaviourBlock` — The scavenger's.
- `static readonly VukahMelee -> BehaviourBlock` — The Vukah's attacks and rules.

## Blends — Blends for `AnimationBlock`'s states: `Walk = Blends.ByDirection("WalkF", "WalkB")`.
- `static ByDirection(string forward, string back, string? left = null, string? right = null) -> Clip` — The engine's move direction picks the animation: forward at 0 deg, back at +/-180 deg, left and right at -90 deg and...
- `static On(string input, params (double At, string Clip)[] clips) -> Clip` — Any input, with an animation at each value.

## BlendSpace — Animations mixed by an input: at each value of the input its animation, blended in between.
- `Circular { get; init; } -> bool?` — The input wraps around, as a direction does (-180 is 180).
- `Clips { get; init; } -> IDictionary<string, string>` — Value of the input -> the glTF animation that plays there.
- `Input { get; init; } -> string` — An input the engine fills (`moveDirection`, `hitDirection`, `lookYaw`, ...), or a name of your own a sequence sets.
- `Nested { get; init; } -> IDictionary<string, BlendSpace>` `0.2.74` — Value of the input -> the blend that plays there, mixed by an input of its own.
- `Smoothing { get; init; } -> double?` `0.2.74` — The engine's smoothing of the input, 0.2 without it; -1: none, for a number that already changes smoothly.

## Bodies — The game's bodies.
- `static readonly Fisher -> BodyBlock` — The fisher trader.
- `static readonly Scavenger -> BodyBlock` — The scavenger's body.
- `static readonly Villager -> BodyBlock` — A villager: the fisher's body.
- `static readonly Vukah -> BodyBlock` — The Vukah's body.

## BodyAttachmentPoint `0.2.58` — A point resolved for one cooked graph and skeleton, independent of any entity or attachment lifetime.
- `Graph { get; } -> Guid` — The cooked animation graph that defines this mapping.
- `Joint { get; } -> string` — The source rig's mapped joint name.
- `JointIndex { get; } -> int` — The joint's index on that skeleton.
- `OffsetMetres(float parentScale) -> Vector3` — The offset in attachment-frame metres for the animated slot path, which has a unit-scale frame.
- `OffsetUnscaled { get; } -> Vector3` — Metres along the joint's local axes at body scale 1.
- `Skeleton { get; } -> Guid` — The graph's skeleton.
- `Slot { get; } -> Slot` — The engine slot to follow on this rig.

## BodyBlock — What a creature is: a model of yours on its skeleton (cooked when the mod builds), or a game creature's body (`Bodies`).
- `AttachmentPoints { get; init; } -> IReadOnlyList<BodyPointBlock>?` `0.2.58` — Named runtime points on this authored body's animation slots.
- `Chains { get; init; } -> IReadOnlyList<ModelChainBlock>?` `0.2.17` — Joint chains of `BodyBlock.Model`'s skeleton the game swings, cooked into the model when the mod builds.
- `Cloth { get; init; } -> IReadOnlyList<ModelClothBlock>?` `0.2.17` — Primitives of `BodyBlock.Model` the game simulates as cloth, cooked into the model when the mod builds (a body in...
- `Colliders { get; init; } -> IReadOnlyList<ColliderBlock>?` — Its collision: the first shape for hits, the second for what it bumps into; one shape is both.
- `HitShapes { get; init; } -> IReadOnlyList<HitShapeBlock>?` `0.2.80` — Joint-attached combat hit shapes (boxes, capsules, spheres) on this authored body's skeleton, without consuming...
- `Key { get; init; } -> string` — How JSON names a premade.
- `Like { get; init; } -> string?` — In JSON, the premade this one starts from.
- `Model { get; init; } -> string?` — A skinned glTF of the mod (its path in the mod's folder).
- `Scale { get; init; } -> double?` — Its size for each creature that has it (1 = as modelled).
- `Size { get; init; } -> BodySize?` — How much room it needs to walk: radius and height in metres, for paths and steps.
- `Skeleton { get; init; } -> string?` — The skeleton's name: the model file's name without its extension when left out.
- `Slots { get; init; } -> IDictionary<Slot, string>?` — The game's attachment slots on the joints of its skeleton: where gear hangs and hits come from.
- `Template { get; init; } -> string?` — A game creature whose body this is (the premades).
- `Tool { get; init; } -> string?` — The item that summons a roster NPC of this body, which a `RosterBlock`'s tool starts from.
- `VisualBounds { get; init; } -> BodyVisualBounds?` `0.2.58` — Optional visual extents for framing this body, in unscaled root-local metres.
- `Workshop { get; init; } -> string?` — A game NPC's workshop: what a vendor on this body sells from (`0x...`).

## BodyFraming `0.2.58` — Builds an orbit profile from body authoring data.
- `static Orbit(EntityId target, BodyVisualBounds bounds, float instanceScale, float viewAngleDegrees = 60, float padding = 1.15, float minimumDistance = 1) -> CameraProfile` — Centres a `CameraRotationMode.FreeOrbit` profile on the bounds and fits their enclosing sphere.

## BodyHitShape `0.2.80` — A verified hit shape resolved against a creature's cooked skeleton (`CreatureHandle.HitShapes`).
- `Center { get; } -> Vector3` — Centre in unscaled joint-local game axes (metres).
- `DamageFactor { get; } -> float` — Configured damage factor (>= 0; default 1).
- `DisplayName { get; } -> string` — Human-readable label (never null or empty).
- `Enabled { get; } -> bool` — Initial enabled state at spawn.
- `HalfLength { get; } -> float` — Half of a capsule's cylinder length in metres (zero for box and sphere).
- `HalfSize { get; } -> Vector3` — Box half-extents in metres (zero for capsule and sphere).
- `Joint { get; } -> string` — Skeleton joint name.
- `JointIndex { get; } -> int` — Joint index in the cooked skeleton.
- `Name { get; } -> string?` — Optional shape name, or `null` when unnamed.
- `Orientation { get; } -> Quaternion` — Normalized joint-local rotation quaternion.
- `Radius { get; } -> float` — Capsule or sphere radius in metres (zero for box).
- `Shape { get; } -> HitShapeKind` — Geometric primitive.

## BodyPointBlock `0.2.58` — A name for an animation slot mapped in the body's `BodyBlock.Slots`.
- `Name { get; init; } -> string` — The case-sensitive lookup name.
- `Offset { get; init; } -> Vector3` — Metres along the unscaled joint's local axes.
- `Seat { get; init; } -> BodySeatBlock?` — An optional rider capsule for the cook's rest-pose clearance checks.
- `Slot { get; init; } -> Slot` — The engine slot whose joint supplies the point's origin and axes.

## BodyPointEffects `0.2.74` — Effects and places at a body's named points: the `AttachmentPoints` of a creature or NPC block's handle.
- `static PlayOn(this IReadOnlyDictionary<string, BodyAttachmentPoint> points, string point, VfxId vfx, EntityId body, float scale = 1, VfxParams? parameters = null, TimeSpan? lifetime = null, float radius = 0) -> VfxHandle` — `Vfx.PlayOn` at the point named `point`: the effect follows that joint of `body`.
- `static ScreenSlotOf(this IReadOnlyDictionary<string, BodyAttachmentPoint> points, string point, EntityId body, out ScreenSlotState state) -> ScreenSlot?` — `Vfx.ScreenSlotOf` for the point named `point`: where this screen draws it, and how fast it goes.

## BodySeatBlock `0.2.58` — An upright rider capsule with its base at the seat, in unscaled body metres for cook diagnostics.
- `BodySeatBlock(float Radius, float Height)`
- `Height { get; init; } -> float` — Full height including caps, at least twice the radius.
- `Radius { get; init; } -> float` — Positive radius.

## BodySize — How much room a body needs: what paths are searched with.
- `BodySize(double Radius, double Height)`
- `Height { get; init; } -> double` — Its height in metres, above 0.
- `Radius { get; init; } -> double` — Half its width in metres, 0 or more.

## BodyVisualBounds `0.2.58` — Visual extents in metres relative to the body's unscaled root, with +X right, +Y up and +Z forward.
- `BodyVisualBounds(Vector3 Min, Vector3 Max)`
- `Max { get; init; } -> Vector3` — Maximum along each local axis.
- `Min { get; init; } -> Vector3` — Minimum along each local axis.

## Capsule — A capsule standing on the ground.
- `static Of(double radius, double height) -> ColliderBlock` — A capsule collider of this radius and height in metres.

## Clip — What a state plays: an animation of the glTF by its name, or a blend of several (`Blends`).
- `Clip()` — An empty clip: set `Clip.Name` or `Clip.Blend`.
- `Clip(string name)` — The glTF animation by its name.
- `Blend { get; init; } -> BlendSpace?` — Several animations mixed by an input, such as the direction a creature walks.
- `BlendCurve { get; init; } -> string?` `0.2.74` — How the weight of the fade into this state goes over `Clip.BlendIn`, one of the engine's curves by its name...
- `BlendIn { get; init; } -> double?` — Seconds it blends in over.
- `Bones { get; init; } -> IReadOnlyList<string>?` — On `AnimationBlock.Hit`: only these joints.
- `static implicit operator Clip(string name) -> Clip` — The glTF animation by its name: the same as `new Clip(name)`.
- `Loop { get; init; } -> bool?` — Plays again from the start.
- `Name { get; init; } -> string?` — The glTF animation.
- `Reference { get; init; } -> string?` — On `AnimationBlock.Hit`: the animation whose pose it is relative to, so it adds to whatever plays.
- `RootMotion { get; init; } -> bool?` — The motion of the root joint moves the creature instead.
- `Speed { get; init; } -> double?` — Plays faster (above 1) or slower.
- `Sync { get; init; } -> bool?` `0.2.74` — Takes over the place in the stride: the clip begins as far through as the state before it was through its own...
- `Then { get; init; } -> AnimState?` — Moves on to this state of the same animation when its clip ends.
- `Timed { get; init; } -> bool?` `0.2.74` — On a state of `AnimationBlock.States`: the server's clock says where in its clip it is, so every screen shows the...

## ClothCapsuleBlock `0.2.17` — A capsule collider of cloth: two spheres and the space between them.
- `ClothCapsuleBlock(ClothSphereBlock A, ClothSphereBlock B)`
- `A { get; init; } -> ClothSphereBlock` — One end: a sphere with its centre, radius and joint.
- `B { get; init; } -> ClothSphereBlock` — The other end: a sphere at a different centre that follows the same joint as `A`.

## ClothColliderBlock `0.2.17` — A shape a body's cloth does not pass through: a `ClothSphereBlock` or a `ClothCapsuleBlock`.
- `ClothColliderBlock(ClothColliderBlock original)`

## ClothSphereBlock `0.2.17` — A sphere collider of cloth, in the model's bind pose: metres, glTF axes (y up), as the model file has them.
- `ClothSphereBlock(double X, double Y, double Z, double Radius, string? Joint = null)`
- `Joint { get; init; } -> string?` — The skeleton joint it follows with all its weight (the joint's name, or `j<index>`).
- `Radius { get; init; } -> double` — Metres, above 0 (known to work up to 8 m).
- `X { get; init; } -> double` — Its centre.
- `Y { get; init; } -> double` — Its centre.
- `Z { get; init; } -> double` — Its centre.

## ColliderBlock — A collision shape of a body, centred on its root.
- `Height { get; init; } -> double` — A capsule's full height, its caps included.
- `Radius { get; init; } -> double` — The radius in metres.
- `Shape { get; init; } -> string` — `capsule` or `sphere`.

## CreatureBlock — A creature: its body, how it moves, how it sees, what it does.
- `AddComponents { get; init; } -> IReadOnlyList<string>?` `0.2.74` — Components of the game's types (`"GenericFeetIKComponent"`) that the creature's own template gets, zeroed, when the...
- `AI { get; init; } -> PartRef<AIBlock>?` — Default: the body's, for a game body; the Vukah's for one of your own.
- `Animation { get; init; } -> PartRef<AnimationBlock>?` — Default: the body's own, for a game body.
- `Behaviour { get; init; } -> PartRef<BehaviourBlock>?` — Default: the body's, for a game body; none for one of your own.
- `Body { get; init; } -> PartRef<BodyBlock>` — The body: a premade (`Bodies`) or one of your own, as a block or the name of one defined once.
- `Drops { get; init; } -> PartRef<LootTableBlock>?` — What it drops when it dies, besides what the game gives it: a `LootTableBlock` of this mod (`"other-mod:name"` for...
- `Name { get; init; } -> string?` — Its name, for logs and Kiln players (vanilla players see the body's own).
- `Spawns { get; init; } -> IReadOnlyList<SpawnBlock>?` — Where it turns up by itself, in place of the game's creatures.
- `Stats { get; init; } -> CreatureStats?` — What it is worth in a fight: its level, its damage and experience factors, and the damage it takes of each kind.
- `Tweak { get; init; } -> FieldValues` `0.2.74` — Game fields set on the creature's own template, by their `Component.field` path (`"ScaleComponent.uniformScale"`)...
- `VisibilityRange { get; init; } -> double?` `0.2.80` — Server-only horizontal replication visibility range in metres (since mod API 0.2.80 (0.2.0-dev.33.37)): how far from...
- `Was { get; init; } -> string?` — The name before a rename: ids come from the oldest name.

## CreatureFlightStates `0.2.58` — The declared flight animation state IDs from the body's cooked graph.
- `CreatureFlightStates()`
- `CreatureFlightStates(uint Grounded, uint Takeoff, uint Hover, uint Forward, uint Touchdown)`
- `Forward { get; init; } -> uint` — The looping state for forward flight.
- `Grounded { get; init; } -> uint` — The stationary state on the ground.
- `Hover { get; init; } -> uint` — The looping state for stationary flight.
- `Takeoff { get; init; } -> uint` — The one-shot state for leaving the ground.
- `Touchdown { get; init; } -> uint` — The one-shot state for making contact at the end of a landing.

## CreatureGaitDriver `0.2.58` — Selects authored ground animation gaits using motion measured while a mod holds the body.
- `MeasuredSpeed { get; } -> double?` — The measured horizontal speed in metres per second over up to the last 200 ms of game time.
- `Reason { get; } -> string?` — Why the driver is waiting or a request was refused.
- `RequestedState { get; } -> uint?` — The graph input id requested for movement.
- `Reset() -> void` — Releases the animation request and forgets the speed history.
- `Stop() -> void` — Stops measuring and releases the gait request.

## CreatureHandle — What `Blocks.Define` gives back for a creature: its variant, template and arsenal, and a way to spawn it.
- `Arsenal { get; } -> Guid?` — Its arsenal, when its behaviour has attacks or rules; null otherwise.
- `AttachmentPoints { get; } -> IReadOnlyDictionary<string, BodyAttachmentPoint>` `0.2.58` — The body's verified named points.
- `DisplayName { get; } -> string` `0.2.58` — The creature's name as players read it: never null or empty, and never the `mod:name` id...
- `DisplayNameSource { get; } -> DisplayNameSource` `0.2.58` — Where `CreatureHandle.DisplayName` comes from: `DisplayNameSource.Mod` for `CreatureBlock.Name`, the game creature's...
- `FlightStates { get; } -> CreatureFlightStates?` `0.2.58` — The body's checked flight animation state IDs, when supplied by its cook.
- `HitShapes { get; } -> IReadOnlyList<BodyHitShape>` `0.2.80` — The body's verified joint-attached combat hit shapes, in authored order.
- `Spawn(WorldPosition at, float yawDegrees = 0, CreatureSpawnOptions? options = null) -> Task<EntityId>` — Spawns one with all its parts.
- `StartGaits(ControlLeaseId lease, int priority = 0) -> CreatureGaitDriver?` `0.2.58` — Starts selecting authored gaits from this body's measured speed on each authoritative server step.
- `StartGaits(RideSessionId ride, int priority = 0) -> CreatureGaitDriver?` `0.2.58` — Starts selecting authored gaits for the calling mod's active ride on this creature template.
- `States { get; } -> IReadOnlyDictionary<string, uint>` — The state ids its animation answers to, by name.
- `Template { get; } -> string` — The template its creatures are: a game creature's, or a new one for a body of its own.
- `Variant { get; } -> string` — The kiln.creatures variant every creature of this block is: `/creature spawn` takes it.
- `VisualBounds { get; } -> BodyVisualBounds?` `0.2.58` — The body's authored visual extents, when supplied.

## CreatureHitShapes `0.2.80` — Runtime control and readback for custom joint-attached hit shapes defined on `BodyBlock.HitShapes`.
Extension members (C# 14): call them on the receiver (`CreatureRef.X`), not on `CreatureHitShapes`.
- `static Get(EntityId creature) -> IReadOnlyList<LiveHitShape>` — Reads the live state of every custom hit-shape part attached to `creature`, or an empty list when the creature has...
- `CreatureRef.GetHitShapes() -> IReadOnlyList<LiveHitShape>` — Reads the live state of every custom hit-shape part on this creature.
- `static IsEnabled(EntityId creature, string name) -> bool?` — Reads the current enabled state of custom hit shapes named `name` on `creature`: `true` if any matching part is...
- `CreatureRef.IsHitShapeEnabled(string name) -> bool?` — Reads the current enabled state of custom hit shapes named `name` on this creature, or `null` when none match.
- `static SetEnabled(EntityId creature, string name, bool enabled) -> int` — Switches every custom hit shape with `name` on `creature` on or off while the creature lives.
- `CreatureRef.SetHitShapeEnabled(string name, bool enabled) -> int` — Switches every custom hit shape with `name` on this creature on or off.

## CreatureStats — What a creature is worth in a fight.
- `Damage { get; init; } -> double?` — Its share of damage dealt, 1 as the game has it.
- `Experience { get; init; } -> double?` — Its share of experience given, 1 as the game has it.
- `Level { get; init; } -> int?` — 1..60: its health and damage follow from it as the game scales them.
- `Takes { get; init; } -> IDictionary<DamageKind, double>` — Damage it takes of a kind, 1 as normal, 0 immune.

## CreatureVisualAttachment `0.2.58` — One transient child of a specific live creature.
- `Change(CreatureVisualHandle look) -> bool` — Requests another look on the same creature.
- `DisplayName { get; } -> string` — The original definition name of this attachment.
- `Remove() -> bool` — Requests teardown.
- `Status { get; } -> AttachmentStatus` — Pending until the server sees the child, then Active.

## CreatureVisualBlock `0.2.58` — A reusable rigid visual on an animated creature point.
- `BodyPoints { get; init; } -> IReadOnlyDictionary<string, BodyAttachmentPoint>?` — For a cooked body, pass its `CreatureHandle.AttachmentPoints`.
- `BodyScale { get; init; } -> float` — Uniform body scale used to convert an authored point's offset into metres, once.
- `DisplayName { get; } -> string` — The model name, or a fallback for an incomplete definition.
- `Model { get; init; } -> string` — A model step name in your cook, or `item:Material_T1_Twigs` for a game's item model.
- `Offset { get; init; } -> Vector3` — Additional metres along the animated joint's axes.
- `Point { get; init; } -> string` — Exact stock slot name such as `Chest`, or a name in `CreatureVisualBlock.BodyPoints`.
- `Rotation { get; init; } -> Quaternion` — Local unit quaternion.
- `Scale { get; init; } -> float` — Positive uniform scale of the attached model, independent of the body scale.

## CreatureVisualHandle `0.2.58` — A defined visual, shared by all creatures wearing this look.
- `Attach(EntityRef creature) -> CreatureVisualAttachment?` — Requests a visual on this live creature.
- `DisplayName { get; } -> string` — This look's definition name.

## CreatureVisuals `0.2.58` — Animated rigid visuals on stock, tamed and authored creatures.
- `static Available { get; } -> bool` — Whether the running server supports parented visual children.
- `static DisplayName { get; } -> string` — The service name for a menu or log.
- `static Points(EntityRef creature, IReadOnlyDictionary<string, BodyAttachmentPoint>? bodyPoints = null) -> IReadOnlyList<string>` — Initialized point names on the live rig.

## EntitySpeechCapabilities `1.0.0` — What speech bubbles and talk menus an entity supports (`Npcs.SpeechCapabilitiesOf`).
enum: None, NativeNpcBubble, NativeNpcMenu, CreatureBubble, CreatureTalkMenu

## FeetBlock `0.2.74` — A creature's feet for the game's foot solver (`AnimationBlock.Feet`, since 0.2.0-dev.33.28).
- `Along { get; init; } -> IReadOnlyDictionary<string, string>?` — Joints that hang on a leg's joint and go where it goes, each with the joint it hangs on: `{ "hoof_L": "toe_L" }`.
- `Legs { get; init; } -> IReadOnlyList<IReadOnlyList<string>>` — Each leg: its joints from the one the solver starts with down to the foot, `["thigh_L", "shin_L", "toe_L"]`.
- `Off { get; init; } -> IReadOnlyList<string>?` — States in which the solver rests, such as a jump.
- `Settings { get; init; } -> Json.Nodes.JsonObject?` — The game's `FeetIKSettings`, field by field; what you leave out is Kiln's for a four-legged creature.
- `Strength { get; init; } -> string?` — A number of your own that sets how much of the solver shows: 0 none, 1 all.

## FlightBlock `1.0.0` — How a creature of yours flies (`AIBlock.Flight`).
- `Acceleration { get; init; } -> double?` — How fast Kiln's hover and momentum flight change speed, in m/s2.
- `FallsWhenHit { get; init; } -> bool?` — True: hits and stuns can take it out of the air.
- `StartsFlying { get; init; } -> bool?` — True: it is in the air from its spawn.

## FlightLooks `1.0.0` — Who picks what a flying creature looks like (`FlightRolesBlock.Looks`).
enum: Game, Mod

## FlightRolesBlock `0.2.58` — Case-sensitive state names in an authored creature's animation graph.
- `Forward { get; init; } -> string?` — A looping forward flight state.
- `Grounded { get; init; } -> string?` — The graph's engine Idle state, used on the ground.
- `Hover { get; init; } -> string?` — A looping stationary flight state.
- `Looks { get; init; } -> FlightLooks` `1.0.0` — Who picks the looks.
- `Takeoff { get; init; } -> string?` — A one-shot takeoff state.
- `Touchdown { get; init; } -> string?` — A one-shot touchdown state.

## GoToTask `1.0.0` — Walk to a place and stay there for the window (capability `routines.anchors`).
- `DisplayName { get; } -> string` — "Go to market".
- `Height { get; init; } -> double` — Metres up or down within which he has arrived (more than 0, at most 2147483.647; kept in whole millimetres).
- `Place { get; init; } -> string` — The place's name, a local name (letters, digits, '-', '_', '.').
- `Radius { get; init; } -> double` — Metres across within which he has arrived (more than 0, at most 2147483.647; kept in whole millimetres).

## HitShapeBlock `0.2.80` — One combat hit shape attached to a skeleton joint on an authored `BodyBlock`.
- `static Box(string joint, Vector3 halfSize, Vector3 center = default(Vector3), string? name = null, float damageFactor = 1, bool enabled = true, Quaternion? orientation = null) -> HitShapeBlock` — Creates a joint-attached box hit shape.
- `static Capsule(string joint, float radius, float halfLength, Vector3 center = default(Vector3), string? name = null, float damageFactor = 1, bool enabled = true, Quaternion? orientation = null) -> HitShapeBlock` — Creates a joint-attached capsule hit shape aligned along the joint's local X axis.
- `Center { get; init; } -> Vector3` — Shape centre in unscaled joint-local game axes (metres).
- `DamageFactor { get; init; } -> float` — Damage multiplier applied to incoming hits on this shape before combat hooks run (default 1; any finite value >= 0).
- `Enabled { get; init; } -> bool` — Whether the shape starts enabled when the creature spawns (default `true`).
- `HalfLength { get; init; } -> float?` — Half of a capsule's cylinder length in metres (default 0; full length is `2 * HalfLength + 2 * Radius`).
- `HalfSize { get; init; } -> Vector3?` — Box half-extents [hx, hy, hz] in metres.
- `Joint { get; init; } -> string` — Skeleton joint name on the body's model.
- `Name { get; init; } -> string?` — Optional free shape name (up to 63 UTF-8 bytes), reported in combat events (`PendingHitEvent.HitShapeName`...
- `Orientation { get; init; } -> Quaternion?` — Optional joint-local rotation quaternion [x, y, z, w].
- `Radius { get; init; } -> float?` — Radius in metres.
- `Shape { get; init; } -> HitShapeKind` — Shape primitive: `HitShapeKind.Box` (default), `HitShapeKind.Capsule`, or `HitShapeKind.Sphere`.
- `static Sphere(string joint, float radius, Vector3 center = default(Vector3), string? name = null, float damageFactor = 1, bool enabled = true) -> HitShapeBlock` — Creates a joint-attached sphere hit shape.

## HitShapeKind `0.2.80` — Geometric primitive of a joint-attached combat hit shape (`HitShapeBlock`).
enum: Box, Capsule, Sphere

## IdleTask `0.2.17` — Stand idle, for the time the game's villager rolls for an idle.

## INpcBlock — The blocks of a creature: what `Blocks.Define` takes for them asks players' games for no more than the parts need.

## InspectTask `0.2.17` — Find something nearby to look at or work on, walk to it and interact (the game's "inspect").

## JobTask `1.0.0` — Walk to a station's place and work there (capability `routines.jobs`).
- `DisplayName { get; } -> string` — "Work at mill".
- `Height { get; init; } -> double` — Metres up or down within which he stands at it (more than 0, at most 2147483.647; kept in whole millimetres).
- `Minutes { get; init; } -> int` — Game minutes of work before the job's effect (0 or more): the mod's own pace.
- `Radius { get; init; } -> double` — Metres across within which he stands at it (more than 0, at most 2147483.647; kept in whole millimetres).
- `Station { get; init; } -> string` — The station's name, a local name (letters, digits, '-', '_', '.').

## LayerBlock — An animation played over the states: always, each time an overlay fires (the engine fires `hit` on a hit reaction), or one of its own per state (`LayerBlock.States`).
- `Blend { get; init; } -> BlendSpace?` — Several animations mixed by an input, in place of `LayerBlock.Clip`.
- `Bones { get; init; } -> IReadOnlyList<string>?` — Only these joints.
- `Clip { get; init; } -> string?` — The glTF animation.
- `FadeIn { get; init; } -> double?` — Seconds it fades in over.
- `FadeOut { get; init; } -> double?` — Seconds it fades out over.
- `Loop { get; init; } -> bool?` `0.2.74` — Plays again from the start when its animation ends.
- `Mode { get; init; } -> string?` `0.2.74` — `override`: it replaces what plays; `additive`: it adds to it, and needs `LayerBlock.Reference`.
- `Name { get; init; } -> string?` — A name for the layer.
- `Overlay { get; init; } -> string?` — `hit`, or a name of your own a sequence fires.
- `Reference { get; init; } -> string?` — The animation whose pose it is relative to: then it adds to what plays.
- `Speed { get; init; } -> double?` — Plays faster (above 1) or slower.
- `States { get; init; } -> IDictionary<AnimState, Clip>?` `0.2.74` — An animation or blend of its own for states of this animation, in place of `LayerBlock.Clip`, `LayerBlock.Blend` and...
- `Weight { get; init; } -> double?` — How strongly the layer applies.

## LiveHitShape `0.2.80` — Live runtime state of one child hit-shape part on a spawned creature (`CreatureHitShapes.Get`).
- `Active { get; } -> bool` — True when the child entity currently exists with its collider toggle active.
- `DamageFactor { get; } -> float` — Damage multiplier applied to hits on this part.
- `DisplayName { get; } -> string` — Human-readable label (never null or empty).
- `Enabled { get; } -> bool` — Desired enabled state of this part (changed by `CreatureHitShapes.SetEnabled`).
- `Joint { get; } -> string?` — Skeleton joint name when known from the creature's definition, else `null`.
- `JointIndex { get; } -> int` — Skeleton joint index driving this part.
- `Name { get; } -> string?` — Optional shape name, or `null` when unnamed.
- `PartEntity { get; } -> EntityId` — The spawned child collider entity carrying this hit shape group.

## ModelChainBlock `0.2.17` — A chain of the skeleton's joints the game swings (its chains2): from `ModelChainBlock.RootJoint`, whose parent stays animated, to `ModelChainBlock.TipJoint` along one...
- `AngleLimit { get; init; } -> double?` `1.0.0` — How far a joint may bend away from its rest, in degrees from 0 to 180, the same at every joint.
- `BendStiffness { get; init; } -> double` — The game's own coefficient (known to work in [0, 1000000]).
- `Colliders { get; init; } -> IReadOnlyList<ClothColliderBlock>` `0.2.74` — Spheres the chain does not pass through: a mane against the neck, a tail against the rump.
- `Damping { get; init; } -> double` — Known to work in [0, 0.99].
- `GravityScale { get; init; } -> double?` `1.0.0` — How much of the game's gravity pulls the chain, 0 (it floats) to 2.55; the game keeps hundredths.
- `Inertia { get; init; } -> double?` `1.0.0` — How much of the body's own motion the joints take over, 0 to 2.
- `ParticleMassKg { get; init; } -> double` — The mass of one moving joint in kg (not of the chain), above 0 (known to work in [0.001, 100]).
- `ParticleRadius { get; init; } -> double` — Metres, [0, 65.535] (stored in u16 millimetres; known to work in [0, 1]).
- `Reach { get; init; } -> IReadOnlyList<double>?` `1.0.0` — How far a joint may move from where the animated pose has it, in metres: one value per joint after the root, up to...
- `RootJoint { get; init; } -> string` — The first joint that swings: a name of the model's skeleton.
- `Stiffness { get; init; } -> double` — The game's own coefficient (known to work in [1, 1000000]).
- `TipJoint { get; init; } -> string` — The last joint, below the root.
- `Wind { get; init; } -> double?` `0.2.82` — How much of the game's breeze moves the chain while the body stands: 0 or null for none, 1 about as the game's cloth...

## ModelClothBlock `0.2.17` — One primitive of a body's model the game simulates as cloth.
- `Colliders { get; init; } -> IReadOnlyList<ClothColliderBlock>` — What it does not pass through.
- `Damping { get; init; } -> double` — Known to work in [0, 0.99].
- `Gravity { get; init; } -> double` — m/s2 downwards (known to work in [0, 50]).
- `MassKg { get; init; } -> double` — The whole cloth's mass in kg, above 0 (known to work in [0.001, 100]), spread over its particles by the area around...
- `Mesh { get; init; } -> int` — The glTF mesh, by its index in the file.
- `ParticleIds { get; init; } -> IReadOnlyList<int>?` — One id (0 or more) per POSITION element of the primitive.
- `Pin { get; init; } -> IReadOnlyList<double>` — One value in [0, 1] per particle, in particle order: 1 holds it on the model (it follows its joint), 0 lets it hang...
- `Primitive { get; init; } -> int` — The primitive of that mesh, by its index.
- `Stiffness { get; init; } -> double` — One stiffness for stretch and bend (known to work in (0, 1]).

## NpcBlock — A friendly NPC: a creature with a conversation (`NpcBlock.Talk`, the quests' `DialogueDefinition`), wares and a place in the roster.
- `AI { get; init; } -> PartRef<AIBlock>?` — How he behaves, as `AIBlock` says it for a creature.
- `Animation { get; init; } -> PartRef<AnimationBlock>?` — Only with an authored roster body (`BodyBlock.Model`): its cooked clips and graph.
- `Behaviour { get; init; } -> PartRef<BehaviourBlock>?` — Decides for him.
- `Body { get; init; } -> PartRef<BodyBlock>` — The body, as a block or the name of one defined once: a game NPC's (`Bodies.Villager`, `Bodies.Fisher`), or an...
- `Combat { get; init; } -> NpcCombat?` `0.2.63` — Give this clone a combat body at startup.
- `Motions { get; init; } -> PartRef<NpcMotionsBlock>?` `0.2.17` — The authored graph states for this roster body's sit, sleep, dialogue and navigation motions.
- `Name { get; init; } -> string` — The name players read, in English; `NpcBlock.Names` adds the other languages.
- `Names { get; init; } -> IDictionary<string, string>?` — Its names in other languages: `{ ["de"] = "Tobin der Wanderer" }`.
- `Place { get; init; } -> NpcPlace?` — Where it is put in the world.
- `Roster { get; init; } -> RosterBlock?` — Its place in the game's roster of NPCs.
- `Routine { get; init; } -> PartRef<RoutineBlock>?` `0.2.17` — Its day plan: a routine of this mod (a handle from `Blocks.Define`, or its name), or a plan written here, which...
- `Talk { get; init; } -> DialogueDefinition?` — What it says: a dialogue (`Dialogues.Define`), or the handle of a `DialogueBlock`...
- `TalkName { get; init; } -> string?` — A dialogue by name, in JSON `"talk"`: a `DialogueBlock` of this mod by its block name, or one of the mod's...
- `Vendor { get; init; } -> VendorBlock?` — What it sells, at its workshop.
- `Was { get; init; } -> string?` — The name before a rename: ids come from the oldest name.
