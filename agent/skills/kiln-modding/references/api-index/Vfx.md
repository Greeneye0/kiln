# Vfx (Kiln.Vfx)

## ClientNightLight `0.2.79` — Client mods: how dark the night is on this player's screen.
- `static Available { get; } -> bool` — This game can draw it: a game client whose build Kiln has read the night light on.
- `static Drawn { get; } -> NightLightDrawn` — What this screen draws now.
- `static Eye { get; } -> NightLightEye` — The game's automatic exposure, for finding an `NightLightOptions.EyeLimit`.
- `static FogGlowAvailable { get; } -> bool` — `NightLightOptions.FogGlow` can be drawn too.
- `static Hold(NightLightOptions options) -> void` — Holds this night on this screen, in place of the calling mod's earlier hold.
- `static Hold(float strength) -> void` — Holds the night at `strength` on this screen: 1 the game's, 0 near black.
- `static Reason { get; } -> string` — Why something here is off; empty when nothing is.
- `static Release() -> void` — Ends the calling mod's hold.
- `static State { get; } -> NightLightState` — What is in force on this screen: what was asked for.

## NightLight `0.2.79` — Server mods: how dark the night is, for everyone or for one player.
- `static Available { get; } -> bool` — A hold here can reach somebody: the channel to Kiln clients is open, or this game draws it itself.
- `static Hold(NightLightOptions options) -> void` — Holds this night for everyone, in place of the calling mod's earlier hold.
- `static Hold(float strength) -> void` — Holds the night at `strength` for everyone (`NightLightOptions.Of`): 1 the game's, 0 near black.
- `static HoldFor(EntityId player, NightLightOptions options) -> void` — Holds this night for one player.
- `static Release() -> void` — Ends the calling mod's hold for everyone.
- `static ReleaseFor(EntityId player) -> void` — Ends the calling mod's hold for this player.
- `static State { get; } -> NightLightState` — What is in force for a player without a hold of their own.
- `static StateFor(EntityId player) -> NightLightState` — What the server's mods hold for this player.

## NightLightDrawn `0.2.79` — The night light as this screen draws it now: the strengths after the fade has got this far, 1 where the game's own light is drawn (nothing held, the night light off...
- `Ambient { get; init; } -> float` — The bounced sky light.
- `Drawing { get; init; } -> bool` — A picture of the world went through the night light in the last second.
- `FogGlow { get; init; } -> float` — The fog's own light; 1 where `ClientNightLight.FogGlowAvailable` is false.
- `Moon { get; init; } -> float` — The moon's light on the ground and the clouds.
- `Night { get; init; } -> float` — How much of the game's night there was in the last picture: 0 day, 1 night; -1 when none was seen.
- `Sky { get; init; } -> float` — The moon's light in the sky.

## NightLightEye `0.2.79` — The game's automatic exposure in the last picture of the world this client drew, for finding `NightLightOptions.EyeLimit`.
- `Black { get; init; } -> float` — The part of the picture that was black, 0..1.
- `Brightness { get; init; } -> float` — The average picture brightness the game measured, log2.
- `Drawing { get; init; } -> bool` — A picture of the world went through the night light in the last second.
- `Exposure { get; init; } -> float` — The exposure the game chose for it, before Kiln's limit.
- `Known { get; init; } -> bool` — The numbers below were read during a hold or its fade, including a hold with all strengths 1.
- `Limit { get; init; } -> float` — The limit in force, where `NightLightEye.LimitShare` is above 0.
- `LimitShare { get; init; } -> float` — 0: no limit; 1: a limit applies; between them while a hold eases in or out.
- `LimitSource { get; init; } -> NightLightLimitSource` `1.0.0` — Why this screen chose its limit.
- `Night { get; init; } -> float` — The game's night in that picture: 0 day, 1 night; -1 when none was seen.
- `OpenSky { get; init; } -> float?` `1.0.0` — The smoothed share of open sky above this camera, 0 under cover to 1 in the open.
- `Used { get; init; } -> float` — The exposure the picture was drawn with.

## NightLightLimitSource `1.0.0` — Why this screen chose its current night exposure limit.
enum: None, Mod, Sky, Default

## NightLightOptions `0.2.79` — A night as a mod asks for it.
- `Ambient { get; init; } -> float` — The sky light bounced into shade.
- `EyeLimit { get; init; } -> float?` — The most the game's automatic exposure may brighten the picture at night, as an exposure factor...
- `Fade { get; init; } -> TimeSpan` — How long the night takes to get there, and back again when this hold ends.
- `FogGlow { get; init; } -> float` — The light the fog gives off by itself (a rainy or foggy night).
- `Moon { get; init; } -> float` — The moon's light on the ground and the clouds.
- `static Of(float strength) -> NightLightOptions` — One number for a night: 1 the game's, 0 near black.
- `Sky { get; init; } -> float` — The moon's light in the visible sky and the sky cube.

## NightLightState `0.2.79` — What is in force, and whose it is.
- `Ambient { get; init; } -> float` — The bounced sky light.
- `DisplayName { get; init; } -> string` — That mod's name, or "The game's night".
- `EyeLimit { get; init; } -> float?` — The exposure limit the hold names; null: Kiln's default.
- `FogGlow { get; init; } -> float` — The fog's own light.
- `FromServer { get; init; } -> bool` — The hold in force is a server mod's (`NightLight`), not a client mod's.
- `Held { get; init; } -> bool` — A hold is in force.
- `HeldBy { get; init; } -> string` — The id of the mod whose hold is in force; empty when none is.
- `Moon { get; init; } -> float` — The moon's light on the ground and the clouds.
- `OwnHold { get; init; } -> NightLightOptions?` — The calling mod's own hold on the same target, in force or not; null when it has none.
- `Sky { get; init; } -> float` — The moon's light in the sky.

## Offset — Where an attached effect sits relative to its slot (keen::ecs::Offset).
- `Offset()`
- `Offset(Vector3 Local = default(Vector3), Vector3 World = default(Vector3), Quaternion? Rotation = null)`
- `Deconstruct(out Vector3 Local, out Vector3 World, out Quaternion? Rotation) -> void`
- `Equals(Offset other) -> bool`
- `Local { get; init; } -> Vector3` — Metres along the slot's own axes.
- `static operator !=(Offset left, Offset right) -> bool`
- `static operator ==(Offset left, Offset right) -> bool`
- `Rotation { get; init; } -> Quaternion?` — The offset's own rotation; null for none.
- `World { get; init; } -> Vector3` — Metres along the world's axes.

## ScreenColor — A colour and how much of it: `"#ff4030"` is all of it.
- `ScreenColor(string Color, float Amount = 1)`
- `Amount { get; init; } -> float` — How much of it, 0 to 1.
- `Color { get; init; } -> string` — The colour as `#rrggbb`.
- `static implicit operator ScreenColor(string color) -> ScreenColor` — A colour in `#rrggbb` form, all of it (`ScreenColor.Amount` 1).
- `static TryParse(string text, out (float R, float G, float B) rgb) -> bool` — `#rrggbb` as sRGB values from 0 to 1.

## ScreenEffect — A full-screen effect.
- `ScreenEffect(ScreenEffect original)`
- `Contrast { get; init; } -> float?` — Around mid grey, 0.05 to 4.
- `Exposure { get; init; } -> float?` — Stops, -8 to 8: 1 is twice as bright.
- `FadeIn { get; init; } -> float?` — Seconds to reach full, 0 to 60.
- `FadeOut { get; init; } -> float?` — Seconds to fade once it ends or is stopped, 0 to 60.
- `Fill { get; init; } -> ScreenColor?` — The whole picture goes to this colour, by its amount: a fade to black, or a flash with a fade out.
- `Gamma { get; init; } -> float?` — Above 1 lifts the mid tones, 0.1 to 5.
- `Length { get; } -> double?` — Seconds from start to gone, or null: until it is stopped.
- `Order { get; init; } -> int?` — Lower runs first.
- `Problems() -> IReadOnlyList<(string Field, string Problem)>` — What is wrong, by field as written in JSON: `("tint.color", "\"red\" is not #rrggbb")`.
- `Saturation { get; init; } -> float?` — 0 is grey, 0 to 4.
- `Seconds { get; init; } -> float?` — Seconds at full, 0 to 3600.
- `Strength { get; init; } -> float?` — 0 to 1: how much of the whole effect shows.
- `Temperature { get; init; } -> float?` — -1 cold to 1 warm, keeping brightness.
- `Tint { get; init; } -> ScreenColor?` — A colour the picture is multiplied by: `"#7fd4ff"`, or with how much: `new ScreenColor("#7fd4ff", 0.5f)`.
- `Vignette { get; init; } -> ScreenVignette?` — Darker (or coloured) edges: `0.6f` is how much, or a `ScreenVignette`.

## ScreenEffects — Full-screen effects: colour grading, a tint, a vignette, fades and flashes (`ScreenEffect`).
- `static Available { get; } -> bool` — A play here would show (client; capability `kiln.screen`), or the relay is open (server; capability `screen.relay`).
- `static IsPlaying(ScreenHandle h) -> bool` — Client: it still shows, fading out included.
- `static Play(ScreenEffect effect) -> ScreenHandle` — Client: plays here.
- `static PlayFor(EntityId player, ScreenEffect effect) -> ScreenHandle` — Server: on one player's Kiln client (the host's own screen when that player is the host).
- `static PlayNear(WorldPosition at, float radius, ScreenEffect effect) -> ScreenHandle` — Server: on the Kiln clients whose player is within `radius` metres of `at`, when it starts.
- `static SetStrength(ScreenHandle h, float strength) -> void` — Changes how much of it shows, 0 to 1, while it plays: for what follows a value, such as health.
- `static ShownOf(ScreenHandle h) -> float?` `1.0.0` — How much of it the last frame drawn showed, 0 to 1: its strength then times where its fade in or fade out stood.
- `static Status() -> ScreenStatus` — What kiln.screen and the relay are doing.
- `static Stop(ScreenHandle h, bool immediate = false) -> void` — Stops it, by its fade out unless `immediate`.
- `static StrengthOf(ScreenHandle h) -> float?` `1.0.0` — The strength it plays at, 0 to 1: its `ScreenEffect.Strength` (1 when left out), or the last...

## ScreenHandle — A playing screen effect: from `ScreenEffects`, for `ScreenEffects.Stop`.
- `ScreenHandle()`
- `ScreenHandle(uint Value)`
- `IsNone { get; } -> bool` — True for `ScreenHandle.None`.
- `static readonly None -> ScreenHandle` — No effect: the default value, what a play that did not start returns.
- `Value { get; init; } -> uint` — The handle's number; 0 is `ScreenHandle.None`.

## ScreenSlot `0.2.74` — A slot of a body, or a point beside it, as this screen last drew it (`Vfx.ScreenSlotOf`).
- `Age { get; init; } -> TimeSpan` — How long ago the picture this comes from was taken: the last frame, so a few milliseconds.
- `Equals(ScreenSlot other) -> bool`
- `Forward { get; } -> Vector3` — The joint's forward axis in the world (unit).
- `static operator !=(ScreenSlot left, ScreenSlot right) -> bool`
- `static operator ==(ScreenSlot left, ScreenSlot right) -> bool`
- `Position { get; init; } -> WorldPosition` — Where it is in the world.
- `Right { get; } -> Vector3` — The joint's right axis in the world (unit).
- `Rotation { get; init; } -> Quaternion` — The joint's turn in the world, without any scale: its right is +X, its up +Y, its forward +Z.
- `Up { get; } -> Vector3` — The joint's up axis in the world (unit).
- `Velocity { get; init; } -> Vector3` — Metres a second the point moved over the last tenth of a second or less, the body's own way and its animation together.

## ScreenSlotState `0.2.74` — What `Vfx.ScreenSlotOf` found.
enum: Drawn, Waiting, NotOnScreen, NoSuchSlot, Unavailable

## ScreenStatus — What kiln.screen and the relay are doing.
- `ScreenStatus(bool Available, bool Native, bool Enabled, bool Ready, int Playing, string Transfer, int Width, int Height, uint Format, long Plays, long Refused, long Frames, long Skipped, double PipelineMs, string Reason, bool Relay, long Sent, long Received)`
- `Available { get; init; } -> bool` — A play would show: on a client, kiln.screen is on; on a server, the relay is open.
- `Enabled { get; init; } -> bool` — It is not switched off, by kiln/config/screen.json or by a failure.
- `Format { get; init; } -> uint` — The Vulkan format (`VkFormat`) of the last swapchain drawn to.
- `Frames { get; init; } -> long` — Presented frames the pass drew into.
- `Height { get; init; } -> int` — Height in pixels of the last swapchain drawn to.
- `Native { get; init; } -> bool` — kiln.screen is in this process (a client).
- `PipelineMs { get; init; } -> double` — How long the pipeline took to build, in milliseconds.
- `Playing { get; init; } -> int` — How many effects are playing.
- `Plays { get; init; } -> long` — Plays since start.
- `Ready { get; init; } -> bool` — The pass is built for the current swapchain: the next frame with an effect draws it.
- `Reason { get; init; } -> string` — Why it is off, "" when it isn't.
- `Received { get; init; } -> long` — Relay messages this process has received.
- `Refused { get; init; } -> long` — Plays refused: kiln.screen was off, or the most it can play at once were already playing.
- `Relay { get; init; } -> bool` — The relay channel `kiln:screen` is open.
- `Sent { get; init; } -> long` — Relay messages this process has sent.
- `Skipped { get; init; } -> long` — Frames left alone because the GPU was still using that image.
- `Transfer { get; init; } -> string` — How the swapchain's values are read: "linear", "sRGB" or "PQ".
- `Width { get; init; } -> int` — Width in pixels of the last swapchain drawn to.

## ScreenVignette — Darker or coloured edges.
- `Amount { get; init; } -> float?` — 0 to 1 at the corners.
- `Color { get; init; } -> string?` — `#rrggbb`.
- `static implicit operator ScreenVignette(float amount) -> ScreenVignette` — The short form: a vignette of this `ScreenVignette.Amount`, in black.
- `Radius { get; init; } -> float?` — Where it starts: 0 the centre, 1 the corners.
- `Softness { get; init; } -> float?` — How far past `ScreenVignette.Radius` it takes to reach full, 0.001 to 2.

## Slot — The game's attachment slots (keen::AttachmentSlot).
enum: Root, Head, Chest, Pelvis, FootL, FootR, FootRL, FootRR, HandR, HandL, KneeR, KneeL, ArmL, Block, HandPalmR, HandPalmL, Generic00, Generic01, Generic02, Generic03, Generic04, Generic05, Generic06, Generic07, Generic08, Generic09, Generic10, Generic11, Generic12, Generic13, Generic14, Generic15, Generic16, Generic17, Generic18, Generic19

## Vfx — Play any VFX from code, at a position or attached to an entity's slot.
- `static Available { get; } -> bool` — Client: kiln.vfx can reach the game on this build (capabilities `kiln.vfx`, `vfx.play`).
- `static ClearDrawDistance(VfxId vfx) -> bool` `1.0.0` — Releases this mod's hold.
- `static DrawDistance(VfxId vfx) -> VfxDrawDistance?` `1.0.0` — Reads a loaded effect's draw distances, or null when unavailable.
- `const EntityParametersComponent = "VfxParametersOverwriteComponent" -> string` `0.2.56` — The per-entity component that overrides it: `useVfxDefaultParameters` (a bool at 0), then the block at 4.
- `static GameLayouts { get; } -> IReadOnlyList<VfxLayout>` `0.2.56` — Every game VFX that takes parameters, in GUID order (about 1,400): for a picker, or to find a VFX by its...
- `static GameLayoutsSource { get; } -> string` `0.2.56` — The game data the catalog of `Vfx.GameLayouts` was read from (its header line, with `svn=` its data build), and in a...
- `static Info(VfxHandle h) -> VfxInfo?` — Details of a handle, null when unknown.
- `static IsKnown(VfxId vfx) -> bool` — Client: the game has this VFX registered.
- `static IsPlaying(VfxHandle h) -> bool` — True while the VFX is queued or held by the FxController (false once it ended, after `Vfx.Stop`, and for unknown...
- `static IsPreloaded(VfxId vfx) -> bool` `1.0.0` — Client: `Vfx.Preload` asked kiln.vfx to keep `vfx` loaded in this session, and it took the request.
- `static Layout(VfxId vfx) -> VfxLayout?` `0.2.56` — What `vfx` takes: its parameters, their types and places, its defaults and a name for players.
- `static Move(VfxHandle h, WorldPosition to, Quaternion? rotation = null) -> VfxMoveResult` `0.2.40` — Moves an effect played at a position (`Vfx.PlayAt`, `Vfx.PlayFor`) to `to`, turned to `rotation` (null keeps its...
- `static MoveAvailable { get; } -> bool` `0.2.40` — True where `Vfx.Move` can move effects: in a game client, when its kiln.vfx can (capability `vfx.move`, the game's...
- `static ParametersOf(VfxHandle h) -> uint[]?` `0.2.74` — The whole 16-word parameter block a VFX plays with now, as `VfxCarried.ParametersOf` gives an entity's: the copy...
- `static PlayAt(VfxId vfx, WorldPosition at, Quaternion? rotation = null, float scale = 1, VfxParams? parameters = null, TimeSpan? lifetime = null, float radius = 0) -> VfxHandle` — Plays `vfx` at `at`.
- `static PlayFor(EntityId player, VfxId vfx, WorldPosition at, VfxParams? parameters = null, TimeSpan? lifetime = null) -> VfxHandle` — Server: plays `vfx` at `at` for one player (their Kiln client).
- `static PlayOn(VfxId vfx, EntityId entity, Slot slot = Slot.Root, Offset offset = default(Offset), VfxParams? parameters = null, TimeSpan? lifetime = null, float radius = 0) -> VfxHandle` — Attaches `vfx` to `entity` at `slot`.
- `static Preload(VfxId vfx) -> void` — Client: keeps the VFX loaded for the session while there is room for it, so its first real play does not start late...
- `static ResourceBudget { get; } -> CapacityQueryResult` `0.2.4` — Client: the game's VFX resources for this process, all mods together (chapter 17's budget).
- `static ScreenSlotOf(EntityId body, Slot slot, out ScreenSlotState state, Vector3 offset = default(Vector3)) -> ScreenSlot?` `0.2.74` — Where a slot of a body is drawn on this screen, and how fast it goes: for what a mod draws or plays there itself...
- `static Set(VfxHandle h, string parameter, Color value) -> void` — Sets a named parameter of a running VFX.
- `static Set(VfxHandle h, string parameter, Vector3 value) -> void` — Sets a named parameter of a running VFX.
- `static Set(VfxHandle h, string parameter, float value) -> void` — Sets a named parameter of a running VFX.
- `static Set(VfxHandle h, string parameter, int value) -> void` — Sets a named parameter of a running VFX.
- `static SetDrawDistance(VfxId vfx, float min, float max) -> bool` `1.0.0` — Requests a draw range in metres for every instance of this effect on this client.
- `static State(VfxHandle h) -> VfxState` — The handle's state.
- `static Status() -> VfxStatus` — kiln.vfx's and the relay's state.
- `static StatusJson() -> string` — Diagnostics as JSON (status and recent handles, client).
- `static Stop(VfxHandle h, bool immediate = false) -> void` — Stops a VFX (any thread on a client; tick thread for server handles).
- `static StopAll(bool immediate = false) -> int` — Stops every VFX the calling mod started (client).
- `const TemplateParametersComponent = "VfxParametersTemplateComponent" -> string` `0.2.56` — The template component that gives every entity of a template its VFX's starting block.
- `static TryGet(VfxHandle h, string parameter, out Color value) -> bool` `0.2.74` — The value a parameter of a VFX has now, in the terms `Vfx.Set` and a play's `VfxParams` take: what the play's...
- `static TryGet(VfxHandle h, string parameter, out Quaternion value) -> bool` `0.2.74` — The value a parameter of a VFX has now, in the terms `Vfx.Set` and a play's `VfxParams` take: what the play's...
- `static TryGet(VfxHandle h, string parameter, out Vector2 value) -> bool` `0.2.74` — The value a parameter of a VFX has now, in the terms `Vfx.Set` and a play's `VfxParams` take: what the play's...
- `static TryGet(VfxHandle h, string parameter, out Vector3 value) -> bool` `0.2.74` — The value a parameter of a VFX has now, in the terms `Vfx.Set` and a play's `VfxParams` take: what the play's...
- `static TryGet(VfxHandle h, string parameter, out Vector4 value) -> bool` `0.2.74` — The value a parameter of a VFX has now, in the terms `Vfx.Set` and a play's `VfxParams` take: what the play's...
- `static TryGet(VfxHandle h, string parameter, out bool value) -> bool` `0.2.74` — The value a parameter of a VFX has now, in the terms `Vfx.Set` and a play's `VfxParams` take: what the play's...
- `static TryGet(VfxHandle h, string parameter, out float value) -> bool` `0.2.74` — The value a parameter of a VFX has now, in the terms `Vfx.Set` and a play's `VfxParams` take: what the play's...
- `static TryGet(VfxHandle h, string parameter, out int value) -> bool` `0.2.74` — The whole-number value of a parameter now: the VFX's unsigned one (what `Vfx.Set` writes), else a signed one of that...
- `static readonly UntilStopped -> TimeSpan` — As a lifetime: runs until `Vfx.Stop`.
- `static Usage { get; } -> VfxUsage?` `0.2.74` — How full the game's effect pools are on this game client, as the last frame read them.

## VfxCarried `0.2.56` — A VFX's parameters on what carries it (K12, since 0.2.0-dev.32.37): a template (a clone, or any template with the parameter component) and an entity.
- `static ParametersOf(EntityId entity) -> uint[]?` — The block an entity's VFX starts with now: its `Vfx.EntityParametersComponent`'s when it has one and uses it, else...
- `static SetParameter(EntityId entity, string name, Color value) -> Task<WorldWriteResult>` — One colour parameter of an entity's VFX.
- `static SetParameter(EntityId entity, string name, Vector3 value) -> Task<WorldWriteResult>` — One three-number parameter of an entity's VFX.
- `static SetParameter(EntityId entity, string name, bool value) -> Task<WorldWriteResult>` — One true-or-false parameter of an entity's VFX.
- `static SetParameter(EntityId entity, string name, float value) -> Task<WorldWriteResult>` — One number parameter of an entity's VFX (`VfxCarried.SetParameters`).
- `static SetParameter(EntityId entity, string name, int value) -> Task<WorldWriteResult>` — One whole-number (or true-or-false, 0 or 1) parameter of an entity's VFX.
- `static SetParameter(GameDataEntry template, string name, Color value) -> int` — One colour parameter of a template's VFX.
- `static SetParameter(GameDataEntry template, string name, Vector3 value) -> int` — One three-number parameter (a position, a direction, a size) of a template's VFX.
- `static SetParameter(GameDataEntry template, string name, bool value) -> int` — One true-or-false parameter of a template's VFX.
- `static SetParameter(GameDataEntry template, string name, float value) -> int` — One number parameter of a template's VFX (`VfxCarried.SetParameters`).
- `static SetParameter(GameDataEntry template, string name, int value) -> int` — One whole-number (or true-or-false, 0 or 1) parameter of a template's VFX.
- `static SetParameters(EntityId entity, VfxParams values) -> Task<WorldWriteResult>` — Sets parameters of the VFX an entity carries, on that entity only: the block of its `Vfx.EntityParametersComponent`...
- `static SetParameters(GameDataEntry template, VfxParams values) -> int` — Sets parameters of the VFX a template carries, for every entity of it that starts after: the words of its...
- `static Tint(EntityId entity, Color color) -> Task<WorldWriteResult>` — Tints an entity's VFX (`VfxLayout.TintParameter`).
- `static Tint(GameDataEntry template, Color color) -> int` — Tints a template's VFX: its `VfxLayout.TintParameter`, the parameter named `color` or else its first colour.

## VfxCloneExtensions `0.2.56` — A VFX's parameters on a template clone (K12, since 0.2.0-dev.32.37).
- `static WithVfxParameters(this GameDataClone clone, VfxId vfx, VfxParams? values = null) -> GameDataClone` — Makes the clone carry `vfx` with these parameters: its `VfxComponentResource.vfx`, and the block (the VFX's defaults...

## VfxDistance `1.0.0` — Distances in metres where an effect starts fading and disappears.
- `VfxDistance()`
- `VfxDistance(float Min, float Max)`
- `Max { get; init; } -> float` — From this distance in metres on, the effect isn't drawn.
- `Min { get; init; } -> float` — From this distance in metres on, the effect fades.

## VfxDrawDistance `1.0.0` — A loaded effect's distances on this client.
- `VfxDrawDistance()`
- `VfxDrawDistance(VfxDistance Game, VfxDistance Shown, VfxDistance? Wanted, VfxDistance? OwnHold)`
- `Game { get; init; } -> VfxDistance` — The game's own distances for this effect.
- `OwnHold { get; init; } -> VfxDistance?` — The distances your mod holds, or null without a hold of its own.
- `Shown { get; init; } -> VfxDistance` — The distances the effect is drawn with now.
- `Wanted { get; init; } -> VfxDistance?` — The distances of the newest hold of any mod, or null without one.

## VfxEndReason — Why a VFX is `VfxState.Stopped` or `VfxState.Failed`.
enum: None, Finished, Stopped, EntityGone, UnknownVfx, StartFailed, TimedOut, WorldEnded, Fault, Refused, NoInstance

## VfxHandle — A running (or finished) VFX.
- `VfxHandle()`
- `VfxHandle(uint Value)`
- `IsNone { get; } -> bool` — True for `VfxHandle.None`.
- `IsRemote { get; } -> bool` — A server-side handle (the VFX was relayed to Kiln clients): it can be stopped, set and moved, and since 1.0 read...
- `static readonly None -> VfxHandle` — No VFX: the default value, what a play that did not start returns.
- `Value { get; init; } -> uint` — The handle's number; 0 is `VfxHandle.None`.

## VfxId — Which VFX: one of the game's by name, one of a mod's, or a GUID.
- `VfxId()` — A VFX by GUID (the same as `VfxId.Of`).
- `VfxId(Guid guid)` — A VFX by GUID (the same as `VfxId.Of`).
- `Equals(VfxId other) -> bool`
- `static Game(string name) -> VfxId` — One of the game's VFX by name.
- `GameName { get; } -> string?` — The name given to `VfxId.Game`, or null.
- `Guid { get; } -> Guid` — The GUID.
- `IsNone { get; } -> bool` — True for `VfxId.None`: no game name and an empty GUID.
- `static Named(ModContext mod, string name) -> VfxId` — The calling mod's VFX `name`: `UUIDv5(<mod>:vfx:<name>)`, the rule of every block id.
- `static Named(string modId, string name) -> VfxId` — A VFX of the mod `modId`, whether or not that mod is here.
- `static readonly None -> VfxId` — No VFX: the default value.
- `static Of(Guid guid) -> VfxId` — Any VFX by GUID.
- `static Of(string guid) -> VfxId` — Any VFX by GUID text.
- `static operator !=(VfxId left, VfxId right) -> bool`
- `static operator ==(VfxId left, VfxId right) -> bool`

## VfxInfo — Details of a VFX.
- `VfxInfo(VfxHandle Handle, VfxState State, VfxEndReason Reason, uint FxHandle, uint Instance, int Thread, EntityId Entity, bool Attached, bool Unmatched, TimeSpan? StartDelay, TimeSpan? Lifetime, WorldPosition Position)`
- `Attached { get; init; } -> bool` — A `Vfx.PlayOn` took effect: the effect is attached to the entity.
- `Entity { get; init; } -> EntityId` — The entity it was played on (`Vfx.PlayOn`); `EntityId.None` for a play at a position.
- `FxHandle { get; init; } -> uint` — The game's FxController handle for it; 0 for none.
- `Handle { get; init; } -> VfxHandle` — The handle asked about.
- `Instance { get; init; } -> uint` — The game's VFX instance behind it; 0 for none yet (for example an attachment that is not resolved yet).
- `Lifetime { get; init; } -> TimeSpan?` — The length the play settled on; `Vfx.UntilStopped` for a loop; null when it is not known (before it started; on the...
- `Offset { get; init; } -> Offset?` `1.0.0` — The offset given to `Vfx.PlayOn`, exactly as given (its rotation null when none was given); null for a play at a...
- `Position { get; init; } -> WorldPosition` — The position it plays at: a play's, then the last `Vfx.Move`'s.
- `Reason { get; init; } -> VfxEndReason` — Why it ended or never started; `VfxEndReason.None` while it has not ended.
- `Rotation { get; init; } -> Quaternion?` `1.0.0` — The rotation given to `Vfx.PlayAt`, then to the last `Vfx.Move` that gave one, exactly as given (the game plays it...
- `Scale { get; init; } -> float?` `1.0.0` — The scale given to `Vfx.PlayAt`, exactly as given (the game plays 0 or less as 1); 1 for `Vfx.PlayFor`; null for a...
- `Slot { get; init; } -> Slot?` `1.0.0` — The slot given to `Vfx.PlayOn`; null for a play at a position.
- `StartDelay { get; init; } -> TimeSpan?` — Time from the request to the game's start of it; null until it started.
- `State { get; init; } -> VfxState` — Where it stands.
- `Thread { get; init; } -> int` — The id of the thread that made the game call.
- `Unmatched { get; init; } -> bool` — The entity could not be verified near the position (a relayed `Vfx.PlayOn`): the effect played at `Position` without...

## VfxLayout `0.2.56` — The parameters a VFX takes and their defaults: the layout of its 64-byte parameter block (the game's `VfxUserEffectParameterDataBlock`), as clients read it from the VFX.
- `Apply(ReadOnlySpan<uint> start, VfxParams? values) -> uint[]` — `values` written over the block `start` (16 words; a template's or an entity's own).
- `Block(VfxParams? values = null) -> uint[]` — The block with `values` over `VfxLayout.Defaults`: what a template, an entity or a play takes.
- `CarrierTemplate { get; } -> string?` — A game template that carries this VFX (its `VfxComponentResource`), or null: many VFX are played only by sequences...
- `Defaults { get; } -> IReadOnlyList<uint>` — The block the VFX plays with when nobody sets anything: 16 words.
- `Describe() -> string` — The parameters as "name (type)", for messages.
- `DisplayName { get; } -> string` — What players call it, never null or empty.
- `DisplayNameSource { get; } -> DisplayNameSource` — Where `VfxLayout.DisplayName` comes from: `DisplayNameSource.Derived` for a game VFX (made from a template's debug...
- `Find(string name) -> VfxParameterInfo?` — The parameter by name (`"radius"`) or hash (`"#1a2b3c4d"`), or null.
- `IsKiln { get; } -> bool` — True for a Kiln VFX (a `VfxBlock` or `Vfx.Define`): `color`, `size`, `speed`, `brightness`, `count`.
- `Parameters { get; } -> IReadOnlyList<VfxParameterInfo>` — Its parameters, in the block's order.
- `SizeParameter { get; } -> VfxParameterInfo?` — The parameter a size sets: a Kiln VFX's `size`; a game VFX's number named `scaleMultiplier`, `scale` or `size`, the...
- `TintParameter { get; } -> VfxParameterInfo?` — The colour parameter a tint sets: the one named `color`, else the first colour, else null (nothing to tint).
- `Vfx { get; } -> Guid` — The VFX.
- `const Words = 16 -> int` — The block's words: 64 bytes.

## VfxMoveResult `0.2.40` — What `Vfx.Move` did with a request (since 0.2.0-dev.32.12).
enum: Moved, Sent, NotFound, Attached, Invalid, Unavailable

## VfxParameterInfo `0.2.56` — One parameter of a VFX: its name, its type and its bytes in the 64-byte block.
- `VfxParameterInfo(string Name, uint NameHash, VfxParameterType Type, uint TypeId, int Offset, int Size)`
- `DisplayName { get; } -> string` — What a player reads for it, never null or empty: `"Light Radius"` for `light_radius`, `"Parameter 1a2b3c4d"` for an...
- `Name { get; init; } -> string` — The name (`"color"`, `"radius"`), or `"#1a2b3c4d"` (the name's hash) for the game's parameters whose names are not...
- `NameHash { get; init; } -> uint` — FNV-1a of the name: what the game matches.
- `Offset { get; init; } -> int` — Its first byte in the block.
- `Size { get; init; } -> int` — Its bytes.
- `Type { get; init; } -> VfxParameterType` — Its type.
- `TypeId { get; init; } -> uint` — The game's DsTypeId of the type.

## VfxParameterType `0.2.56` — The type of a VFX parameter, as the game's data says it (its DsTypeId).
enum: Unknown, Float, Float2, Float3, Float4, Color, Int, UInt, Bool, Quaternion, Model, Mesh, JointCollection

## VfxParams — Named parameters of an effect, set when it starts.
- `Count { get; } -> int` `0.2.56` — How many values are set.
- `Has(string name) -> bool` `0.2.71` — Whether a value is set under `name` (or its `"#1a2b3c4d"` hash, which is the same parameter).
- `Set(string name, Color value) -> VfxParams` — Adds a colour parameter.
- `Set(string name, Quaternion value) -> VfxParams` `0.2.56` — Adds a rotation parameter.
- `Set(string name, Vector2 value) -> VfxParams` `0.2.56` — Adds a two-number parameter (most often a min and a max).
- `Set(string name, Vector3 value) -> VfxParams` — Adds a vector parameter.
- `Set(string name, Vector4 value) -> VfxParams` `0.2.56` — Adds a four-number parameter.
- `Set(string name, bool value) -> VfxParams` `0.2.56` — Adds a true-or-false parameter.
- `Set(string name, float value) -> VfxParams` — Adds a float parameter.
- `Set(string name, int value) -> VfxParams` — Adds an integer parameter.
- `TryGet(string name, out Color value) -> bool` `0.2.71` — The colour `VfxParams.Set` set under `name` (the last one); false as `VfxParams.TryGet`.
- `TryGet(string name, out Quaternion value) -> bool` `0.2.71` — The rotation `VfxParams.Set` set under `name` (the last one); false as `VfxParams.TryGet`.
- `TryGet(string name, out Vector2 value) -> bool` `0.2.71` — The two numbers `VfxParams.Set` set under `name` (the last one); false as `VfxParams.TryGet`.
- `TryGet(string name, out Vector3 value) -> bool` `0.2.71` — The vector `VfxParams.Set` set under `name` (the last one); false as `VfxParams.TryGet`.
- `TryGet(string name, out Vector4 value) -> bool` `0.2.71` — The four numbers `VfxParams.Set` set under `name` (the last one); false as `VfxParams.TryGet`.
- `TryGet(string name, out bool value) -> bool` `0.2.71` — The true-or-false value `VfxParams.Set` set under `name` (the last one); false as `VfxParams.TryGet`.
- `TryGet(string name, out float value) -> bool` `0.2.71` — The float `VfxParams.Set` set under `name`: the last one when it was set more than once.
- `TryGet(string name, out int value) -> bool` `0.2.71` — The integer `VfxParams.Set` set under `name` (the last one); false as `VfxParams.TryGet`.

## VfxPoolUse `0.2.74` — One of the game's effect pools on this client.
- `VfxPoolUse()`
- `VfxPoolUse(int Running, int Max, int Peak)`
- `Max { get; init; } -> int` — How many it holds.
- `Peak { get; init; } -> int` — The most seen in it since this world loaded.
- `Running { get; init; } -> int` — How many are in it now.

## VfxState — Where a VFX stands.
enum: None, Pending, Playing, Stopped, Failed

## VfxStatus — kiln.vfx's state.
- `VfxStatus(bool Available, bool Native, bool Guard, bool Controller, bool SystemReady, bool Simulated, uint Registered, uint MapCapacity, int Thread, uint Live, ulong Played, ulong Failed, ulong Refused, ulong Updates, bool Relay, long RelaySent, long RelayReceived)`
- `Available { get; init; } -> bool` — The same as `Vfx.Available`.
- `Controller { get; init; } -> bool` — An FxController update ran and no world has ended since.
- `Failed { get; init; } -> ulong` — Kiln's plays that never started.
- `Guard { get; init; } -> bool` — The guard is hooked and its map layout checked out.
- `Live { get; init; } -> uint` — Kiln's handles that are pending or playing.
- `MapCapacity { get; init; } -> uint` — The capacity of the game's VFX map.
- `Native { get; init; } -> bool` — kiln.vfx is in this process (a client).
- `Played { get; init; } -> ulong` — Kiln's plays that reached the FxController.
- `Refused { get; init; } -> ulong` — Requests the guard refused: ones that would have aborted the game.
- `Registered { get; init; } -> uint` — How many VFX are in the game's map.
- `Relay { get; init; } -> bool` — The relay channel `kiln:vfx` is open.
- `RelayReceived { get; init; } -> long` — Relay messages this process has received.
- `RelaySent { get; init; } -> long` — Relay messages this process has sent.
- `Simulated { get; init; } -> bool` — A simulated game (labs and tests only).
- `SystemReady { get; init; } -> bool` — The game's VFX system has entries in its map.
- `Thread { get; init; } -> int` — The thread of the FxController update; 0 when not seen yet.
- `Updates { get; init; } -> ulong` — FxController updates seen.

## VfxUsage `0.2.74` — How full the game's effect pools are (`Vfx.Usage`).
- `Effects { get; init; } -> VfxPoolUse` — Effects and sounds that game objects and mods play, visual effects and audio together.
- `Equals(VfxUsage other) -> bool`
- `Instances { get; init; } -> VfxPoolUse` — Visual effects in the world.
- `static operator !=(VfxUsage left, VfxUsage right) -> bool`
- `static operator ==(VfxUsage left, VfxUsage right) -> bool`
- `Simulating { get; init; } -> VfxPoolUse` — The visual effects the graphics card is simulating.
