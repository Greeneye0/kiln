# Visuals (Kiln.Visuals)

## CreatureAttachment `0.2.61` — A snapshot of an independent attachment on a creature's rig.
- `DisplayName { get; } -> string` — "Visuals_Sword_01 on HandR": the child's template and its slot.
- `Hide(TimeSpan duration) -> IDisposable` `0.2.63` — Asks matching Kiln clients to hide this attachment for the given real time.
- `Model { get; } -> GameModelRef` — The attachment's look: a live model reference bound to this child incarnation (not portable, never saved).
- `Parent { get; } -> EntityRef` — The creature the attachment hangs on (the reference `CreatureAttachments.List` was given).
- `Point { get; } -> string` — The game's slot label on the creature's rig, such as "HandR" or "Generic03".
- `TemplateName { get; } -> string` `0.2.63` — The child's template name when the game supplies it, otherwise an empty string.

## CreatureAttachments `0.2.61` — Lists a creature's existing visual attachments (since 0.2.0-dev.33.3).
- `static DisplayName { get; } -> string` — "Creature attachments".
- `static List(EntityRef creature) -> IReadOnlyList<CreatureAttachment>` — Independent rigid attachments in ascending child order, on the hosted server world's tick thread.
- `const ListCapability = "visuals.creature_attachments" -> string` — The capability row of `CreatureAttachments.List`.
- `static ListForHiding(EntityRef creature) -> IReadOnlyList<CreatureAttachment>` `0.2.63` — Independent slot children with a dynamic model, including children with their own animation.
- `static TryList(EntityRef creature, out IReadOnlyList<CreatureAttachment> attachments, out string reason) -> bool` — `CreatureAttachments.List` without exceptions for an unsupported or absent creature: false with the reason instead...
- `const VisibilityCapability = "visuals.attachment_visibility" -> string` `0.2.63` — Server discovery and timed visibility requests for independent attachment models.

## CreatureModelChangedEvent `0.2.74` — A creature is now drawn with another model in this game.
- `Before { get; } -> GameModelRef` — The model it was drawn with.
- `Entity { get; } -> EntityId` — The creature.
- `Involves(EntityId entity) -> bool`
- `Now { get; } -> GameModelRef` — The model it is drawn with now.

## CreatureModelInfo `0.2.74` — One creature's look as this game has it (`CreatureModels.TryGet`).
- `Chosen { get; } -> GameModelRef` — The model a mod chose for it; `GameModelRef.None` without one.
- `DisplayName { get; } -> string` — A name to show for the creature, never null or empty.
- `Entity { get; } -> EntityId` — The creature.
- `Model { get; } -> GameModelRef` — The model it is drawn with now.
- `OwnModel { get; } -> GameModelRef` — Its template's own model.
- `Reason { get; } -> string` — Why the chosen model is not used (`CreatureModelState.Refused`), "" otherwise.
- `State { get; } -> CreatureModelState` — Where the look stands.
- `Template { get; } -> Guid` — Its template's GUID.
- `TemplateName { get; } -> string` — The template's name, "" when unknown.
- `Variant { get; } -> string?` — The id of the `CreatureVariant` the server applied to it, null without one.

## CreatureModels `0.2.74` — Which model each living creature is drawn with, on the server and on every player's game.
- `static Available { get; } -> bool` — Whether a creature's model can be changed (or, on a dedicated server, chosen for the players).
- `const Capability = "visuals.creature_model" -> string` — The capability that says a creature's model can be changed on this build.
- `static TryGet(EntityId creature, out CreatureModelInfo info) -> bool` — The creature's look in this game, also for one nobody changed (then `CreatureModelInfo.Model` is its template's own).

## CreatureModelState `0.2.74` — Where a creature's look stands in this game.
enum: Own, Loading, Chosen, Refused

## CreatureModelStates `0.2.74` — Display names of `CreatureModelState` values.
- `static DisplayName(CreatureModelState state) -> string` — A readable name of `state`, never null or empty.

## GliderWing `1.0.0` — Turn the glider's rigid wing around the hand mount for everyone watching a player.
- `static Clear(EntityId player) -> bool` — Remove this mod's turn.
- `static Of(EntityId player) -> Quaternion?` — The latest turn on either side, or null when no mod is turning this wing.
- `static Set(EntityId player, Quaternion rotation) -> bool` — Apply a local turn, for example the roll of a body trick.

## ItemDyeResult `1.0.0` — The result of setting an item's dye channel.
enum: Applied, NoChannel, ModelUnavailable, ModUnloaded

## ModelColors `0.2.74` — Colour and glow of one creature's own model (`Visuals.SetModelColors`).
- `Duration { get; init; } -> TimeSpan?` — How long they stay; null (the default) until cleared.
- `FadeSeconds { get; init; } -> float` — Seconds each client takes from what it shows to these colours, 0 to 60.
- `Glow { get; init; } -> Color` — Multiplies the light the model's materials give off (their emissive).
- `Priority { get; init; } -> int` — Between mods on one creature the higher priority shows, at the same priority the later call.
- `Pulse { get; init; } -> ModelPulse?` — A beat of the glow that each client works out by itself; null (the default): steady.
- `Tint { get; init; } -> Color` — Multiplies the model's colour.

## ModelPulse `0.2.74` — A beat of the glow (`ModelColors.Pulse`): it swells and falls between all of `ModelColors.Glow` and `Low` of it, once every `Seconds`.
- `ModelPulse()`
- `ModelPulse(float Low, float Seconds)`
- `Low { get; init; } -> float` — The share of the glow at the bottom, 0 to 1.
- `Seconds { get; init; } -> float` — One beat, 0.1 to 60.

## OverlayGrowth `1.0.0` — How an overlay's image comes in as its strength rises.
enum: Spread, Fade

## OverlayLayer `1.0.0` — One layer of a whole-character overlay (`Visuals.SetOverlay`): a mod's image over everything a character wears and holds, such as blood, mud, ash or snow.
- `Color { get; init; } -> Color` — A tint over the image.
- `Cover { get; init; } -> float` — 0 stains what is under it, 1 paints over it.
- `FadeTime { get; init; } -> float` — Seconds to get to `OverlayLayer.Strength` from the strength shown now (from 0 for a new layer).
- `Growth { get; init; } -> OverlayGrowth` — How the image comes in as the strength rises.
- `Key { get; init; } -> string` — Tells this mod's layers apart on one character: setting a layer replaces this mod's layer with the same key.
- `Opacity { get; init; } -> float` — 0 to 1: the most the layer ever hides.
- `Priority { get; init; } -> int` — A layer with a higher priority is on top, across all mods.
- `Roughness { get; init; } -> float?` — 0 mirror to 1 matt; null keeps the surface's own.
- `Softness { get; init; } -> float` — For `OverlayGrowth.Spread`: how wide the edge of the filled part is, 0 to 1.
- `Strength { get; init; } -> float` — 0 to 1: how far the layer has come in.
- `Texture { get; init; } -> string?` — A PNG in the mod's folder (`overlays/blood.png`), up to 16384 x 16384 (tested up to 4096 x 4096; larger images warn...
- `TileSize { get; init; } -> float` — How many metres of the character one image covers.

## OverlayState `1.0.0` — One overlay layer a character has now (`Visuals.OverlayOf`, `Visuals.OverlaysOf`).
- `CurrentStrength { get; init; } -> float` — The strength shown now, 0 to 1.
- `DisplayName { get; } -> string` — Whose and which, for a player or an admin: "\<mod's name>: \<key>" ("Blood and Mud: blood"), the mod's id when this...
- `FadeRemaining { get; init; } -> float` — Seconds until the strength stops changing; 0 when it has.
- `Key { get; init; } -> string` — The layer's `OverlayLayer.Key`.
- `Layer { get; init; } -> OverlayLayer` — The layer as it was set.
- `Mine { get; init; } -> bool` — The mod whose code reads set it, on a joined client too: this is the layer `Visuals.OverlayOf` answers for its key.
- `Mod { get; init; } -> string` — The id of the mod that set it.

## PlayerAttachment `1.0.0` — A temporary, rigid item model on a player.
- `PlayerAttachment(string Joint, EquipmentSlot? Slot = null, ItemId Item = default(ItemId))`
- `HideOriginal { get; init; } -> bool` — Hide a matching dynamic model attached to the player's back while showing this copy.
- `HideWhenDrawn { get; init; } -> bool` — Hide this copy while the player's ranged weapon is in hand.
- `Item { get; init; } -> ItemId` — Show this item even when the player does not own it.
- `Joint { get; init; } -> string` — One player bone, for example `j15_Chest`.
- `Offset { get; init; } -> Vector3` — Metres along the joint's local axes.
- `Rotation { get; init; } -> Quaternion` — Local turn after the joint's own turn.
- `Scale { get; init; } -> float` — Uniform size of just this copy.
- `Slot { get; init; } -> EquipmentSlot?` — Follow the item equipped here, including changes to it.

## PlayerAttachments `1.0.0` — Show a copy of an item in a registered body place.
- `static Clear(EntityId player, string place) -> bool` — Remove this mod's choice on the server, revealing what was underneath it.
- `static EndTryOn(EntityId player, string place) -> bool` — End this mod's local preview and show the previous choice again.
- `static Of(EntityId player, string place) -> PlayerAttachmentState?` — The server's choice in this place on either side, or null if there is none.
- `static Set(EntityId player, string place, PlayerAttachment attachment) -> bool` — Show this mod's choice to everyone.
- `static Shown(EntityId player, string place) -> PlayerAttachmentState?` — The local choice including previews, or null if empty, unresolved or hidden while drawn.
- `static TryOn(EntityId player, string place, PlayerAttachment attachment) -> bool` — Show a named item or try a new fit for the server's item source here on this screen only.

## PlayerAttachmentState `1.0.0` — The latest choice in a place and the item it currently follows.
- `PlayerAttachmentState(PlayerAttachment Attachment, ItemId Item, Guid Model)`
- `Attachment { get; init; } -> PlayerAttachment` — How the model follows the player.
- `DisplayName { get; } -> string` — The resolved item's name for players, falling back to its number or the joint for an empty place.
- `Item { get; init; } -> ItemId` — The resolved item, or none for an empty slot.
- `Model { get; init; } -> Guid` — The item's render model, or empty while unavailable.

## PropModelChangedEvent `1.0.0` — A placed piece is now drawn with another model in this game.
- `Before { get; } -> GameModelRef` — The model it was drawn with.
- `Entity { get; } -> EntityId` — The piece.
- `Involves(EntityId entity) -> bool`
- `Now { get; } -> GameModelRef` — The model it is drawn with now.

## PropModelInfo `1.0.0` — One placed piece's look as this game has it (`PropModels.TryGet`).
- `Chosen { get; } -> GameModelRef` — The model chosen for it, by a mod or by its looks; `GameModelRef.None` without one.
- `DisplayName { get; } -> string` — A name to show for the piece, never null or empty.
- `Entity { get; } -> EntityId` — The piece.
- `Model { get; } -> GameModelRef` — The model it is drawn with now.
- `OwnModel { get; } -> GameModelRef` — Its template's own model.
- `Reason { get; } -> string` — Why the chosen model is not used (`PropModelState.Refused`), "" otherwise.
- `State { get; } -> PropModelState` — Where the look stands.
- `Template { get; } -> Guid` — Its template's GUID.
- `TemplateName { get; } -> string` — The template's name, "" when unknown.

## PropModels `1.0.0` — The model one placed piece is drawn with: a full and an empty shelf, a lit lamp, a sign with another picture.
- `static Available { get; } -> bool` — Whether a placed piece's model can be changed (or, on a dedicated server, chosen for the players).
- `const Capability = "visuals.prop_model" -> string` — The capability that says a placed piece's model can be changed on this build.
- `static Set(EntityId piece, GameModelRef model) -> void` — Chooses the model for `piece` on the server tick thread.
- `static TryGet(EntityId piece, out PropModelInfo info) -> bool` — The piece's look in this game, also for one nobody changed (then `PropModelInfo.Model` is its template's own).

## PropModelState `1.0.0` — Where a placed piece's look stands in this game.
enum: Own, Loading, Chosen, Refused

## PropModelStates `1.0.0` — Display names of `PropModelState` values.
- `static DisplayName(PropModelState state) -> string` — A readable name of `state`, never null or empty.

## SeenGear `1.0.0` — What a player is seen in, in one slot (`Visuals.Seen`).
- `SeenGear()`
- `SeenGear(VisualSlot Slot, SeenGearState State, ItemId Item, EntityId Entity, EntityId AttachTo, Slot AttachSlot)`
- `AttachSlot { get; init; } -> Slot` — The slot of `AttachTo` for that effect.
- `AttachTo { get; init; } -> EntityId` — The entity to play an effect on (`Vfx.PlayOn`), right on a server and on a client: the wing itself, the player for...
- `DisplayName { get; } -> string` — The name players see for the piece, never null or empty: in the player's language on a game client, English on a...
- `Entity { get; init; } -> EntityId` — The entity that is drawn: the wing, the weapon or the shield itself, else the player.
- `Is(string nameOrId) -> bool` — Whether the piece seen there is the one called `nameOrId`, on a server, a host and a joined client alike.
- `IsShown { get; } -> bool` — Something is seen there: `SeenGearState.OnBody` or `SeenGearState.OwnEntity`.
- `Item { get; init; } -> ItemId` — The item that is shown: a mod's look before the vanity piece before the armour.
- `Name { get; } -> string` — The piece's internal name (`Items.NameOf`): what `SeenGear.Is` takes and never changes with the language.
- `Slot { get; init; } -> VisualSlot` — The slot asked for.
- `State { get; init; } -> SeenGearState` — What was found.

## SeenGearChangedEvent `1.0.0` — What a player is seen in changed, in one slot: a piece put on or off, a vanity piece, a look a mod set, a weapon drawn or put away, a wing opened or closed, a cloak.
- `Before { get; } -> SeenGear` — What was seen there before.
- `Involves(EntityId entity) -> bool` — For event filters (`EventFilter`): the player.
- `Now { get; } -> SeenGear` — What is seen there now.
- `Player { get; } -> EntityId` — The player.
- `Slot { get; } -> VisualSlot` — The slot that changed.

## SeenGearState `1.0.0` — What `Visuals.Seen` found in a slot.
enum: Unknown, Empty, OnBody, OwnEntity

## SeenGearStateNames `1.0.0` — Names of `SeenGearState`.
- `static DisplayName(this SeenGearState state) -> string` — The state in English, never null or empty: "Can't be read now", "Nothing", "On the body", "Its own entity".

## ShownModelColors `0.2.74` — What one creature is shown with (`Visuals.ModelColorsOf`).
- `Colors { get; init; } -> ModelColors` — The colours that show.
- `Mine { get; init; } -> bool` — True when they are the calling mod's; false when another mod's show, and always on a joined client.

## SlotLook `1.0.0` — An extra equipment slot and where its item is shown (`Visuals.SetSlotLook`).
- `SlotLook(ExtraEquipmentSlot Slot, VisualSlot Shown, VisualOverrideFlags Flags)`
- `DisplayName { get; } -> string` — The extra slot's name.
- `Flags { get; init; } -> VisualOverrideFlags` — How it is shown.
- `Shown { get; init; } -> VisualSlot` — Where the item is shown.
- `Slot { get; init; } -> ExtraEquipmentSlot` — The extra slot that holds the item.

## SwingingLine `1.0.0` — A line of own bones the game swings (`BoneSetInfo.Lines`).
- `SwingingLine(string RootBone, string TipBone, double Wind)`
- `RootBone { get; init; } -> string` — The first bone that swings, as the glTF file has it.
- `TipBone { get; init; } -> string` — The last bone of the line.
- `Wind { get; init; } -> double` — How much of the breeze moves it: 0 for none, 1 as the game's cloth is meant to look beside it.

## VisualColors `0.2.54` — The three tint colours a dye gives an armour piece, shield or weapon: the same three values a vanilla dye carries (its `itemColorCombinationSetup`), which the game...
- `VisualColors()`
- `VisualColors(Color Color0, Color Color1, Color Color2)`
- `static All(Color color) -> VisualColors` — All three tint channels in one colour.
- `Color0 { get; init; } -> Color` — The first tint colour (a dye's `color0`, usually the main cloth or leather).
- `Color1 { get; init; } -> Color` — The second tint colour (`color1`).
- `Color2 { get; init; } -> Color` — The third tint colour (`color2`).

## VisualOverride `0.2.51` — A single visual override entry for one `VisualSlot` on an entity: show another item's look, hide the slot's visual, recolour it, or clear the calling mod's override.
- `VisualOverride()`
- `VisualOverride(VisualSlot Slot, ItemId? Item = null, bool Hidden = false, ItemId? Dye = null, VisualOverrideFlags Flags = VisualOverrideFlags.None, int Priority = 0)`
- `static Clear(VisualSlot slot) -> VisualOverride` — Creates a clear entry that removes the calling mod's override on `slot` (an entry with no `VisualOverride.Item`, not...
- `Colors { get; init; } -> VisualColors?` `0.2.54` — Custom tint colours for the slot, drawn in place of its dye's colours; null (the default) keeps the dye's.
- `Deconstruct(out VisualSlot Slot, out ItemId? Item, out bool Hidden, out ItemId? Dye, out VisualOverrideFlags Flags, out int Priority) -> void`
- `Dye { get; init; } -> ItemId?` — Optional dye palette item to apply instead of the worn item's dye (ignored when `VisualOverrideFlags.ClearDye` is...
- `Equals(VisualOverride other) -> bool`
- `Flags { get; init; } -> VisualOverrideFlags` — Optional override behaviour flags.
- `Hidden { get; init; } -> bool` — True to hide the slot's visual without removing the real equipped item or changing its stats.
- `static Hide(VisualSlot slot, int priority = 0) -> VisualOverride` — Creates a visual override that hides `slot` without altering the equipped item or its stats.
- `Item { get; init; } -> ItemId?` — Item whose visual model, entity, or glider template to display, or null when hiding or clearing.
- `static operator !=(VisualOverride left, VisualOverride right) -> bool`
- `static operator ==(VisualOverride left, VisualOverride right) -> bool`
- `Priority { get; init; } -> int` — Layer priority across mods; higher priority wins (default 0).
- `static Recolor(VisualSlot slot, VisualColors colors, int priority = 0) -> VisualOverride` `0.2.54` — Creates an override that keeps whatever the entity wears in `slot` and draws it with `colors` instead of its dye's...
- `static Show(VisualSlot slot, ItemId item, ItemId? dye = null, VisualOverrideFlags flags = VisualOverrideFlags.None, int priority = 0) -> VisualOverride` — Creates a visual override that displays `item`'s appearance in `slot`.
- `Slot { get; init; } -> VisualSlot` — The visual slot to override or clear.

## VisualOverrideFlags `0.2.51` — Behaviour modifiers for a `VisualOverride`.
enum: None, ApplyWhenEmpty, ClearDye, PreserveAnimationSets

## Visuals `0.2.51` — Entity equipment and glider visual overrides (armour, shields, main-hand weapons, and gliders) with priority layering across mods, client-only local try-on preview...
- `static AddCloakSlot() -> ExtraEquipmentSlot?` `1.0.0` — Give players a slot for a cloak, beside the chest piece they wear.
- `static AddGliderSlot() -> ExtraEquipmentSlot?` `1.0.0` — Give players a slot for a glider that is only looked at: the wing they see is this one, while flight, stamina and...
- `static Available { get; } -> bool` — True when equipment visual overrides (`Visuals.EquipmentCapability`) are active in this process.
- `static Clear(EntityId entity, VisualSlot slot) -> void` — Clears the calling mod's server-authoritative visual override for `slot` on `entity`, falling back to any...
- `static ClearAll(EntityId entity) -> void` — Clears all of the calling mod's server-authoritative visual overrides on `entity`, leaving other mods' overrides...
- `static ClearAllLocalPreview() -> void` — Clears all of the calling mod's client-only local preview overrides on the local player.
- `static ClearHeldGlow(EntityId entity) -> void` `0.2.65` — Clears the calling mod's server-authoritative held-weapon glow on `entity`, falling back to any lower-priority mod...
- `static ClearInvisibleOutline(EntityId player) -> bool` `1.0.0` — Remove this mod's request for the player's own outline.
- `static ClearItemColors(ItemInstanceRef item) -> bool` `0.2.54` — Removes the tint colours `Visuals.SetItemColors` kept on `item`; its wearer goes back to the item's dye within a...
- `static ClearItemTint(ItemInstanceRef item) -> bool` `1.0.0` — Remove the item's whole-model multiplier, leaving dyes alone.
- `static ClearLocalHeldGlowPreview() -> void` `0.2.65` — Clears the calling mod's client-only local held-weapon glow preview on the local player, revealing any underlying...
- `static ClearLocalOverlayPreview(string key = "") -> void` `1.0.0` — Takes this mod's preview with `key` off the local player.
- `static ClearLocalPreview(VisualSlot slot) -> void` — Clears the calling mod's client-only local preview override for `slot` on the local player, revealing any underlying...
- `static ClearModelColors(EntityId entity, float fadeSeconds = 0) -> void` `0.2.74` — Ends the calling mod's colours on `entity`.
- `static ClearOverlay(EntityId entity, string key = "", float fadeTime = 0) -> bool` `1.0.0` — Takes this mod's layer with `key` off `entity`, at once or fading to nothing over `fadeTime` seconds.
- `static ClearOverlays(EntityId entity, float fadeTime = 0) -> bool` `1.0.0` — Takes every layer this mod put on `entity` off, as `Visuals.ClearOverlay` does one.
- `static ClearSlotLook(ExtraEquipmentSlot slot) -> bool` `1.0.0` — Stop showing the extra slot's item: takes back this mod's `Visuals.SetSlotLook`.
- `static CloakSlot { get; } -> ExtraEquipmentSlot?` `1.0.0` — The local registration for a cloak, including during the reload grace period, or null if absent...
- `static ColorsAvailable { get; } -> bool` `0.2.54` — True when tint colours (`Visuals.ColorsCapability`) are available in this process.
- `const ColorsCapability = "visuals.colors" -> string` `0.2.54` — Capability row for tint colours (`VisualOverride.Colors`, `Visuals.SetItemColors`): kiln.visuals v2 with its...
- `static Effective(EntityId entity, VisualSlot slot) -> VisualOverride?` — Returns the current effective winning visual override for `slot` on `entity` across all active layers (including...
- `static EffectiveChanged -> Action<EntityId, VisualSlot>?` — Raised on the server tick thread when the winning server-authoritative visual override for an `(entity, slot)` pair...
- `static EffectiveHeldGlow(EntityId entity) -> WeaponGlow?` `0.2.65` — Returns the current effective winning held-weapon glow on `entity` across all active layers (including any client...
- `const EquipmentCapability = "visuals.equipment" -> string` — Capability row for equipment visual overrides (`VisualSlot.Head` through `VisualSlot.MainHand`).
- `static GliderAvailable { get; } -> bool` — True when glider visual overrides (`Visuals.GliderCapability`) are active in this process.
- `const GliderCapability = "visuals.glider" -> string` — Capability row for glider visual overrides (`VisualSlot.Glider`).
- `static GliderSlot { get; } -> ExtraEquipmentSlot?` `1.0.0` — The local registration for a cosmetic glider, including during the reload grace period, or null if absent...
- `static HeldGlowAvailable { get; } -> bool` `0.2.65` — True when held-weapon mesh glows (`Visuals.HeldGlowCapability`) are available in this process.
- `const HeldGlowCapability = "visuals.held_glow" -> string` `0.2.65` — Capability row for held-weapon mesh glows (`Visuals.SetHeldGlow`, `Visuals.SetLocalHeldGlowPreview`): active on...
- `static HeldGlowChanged -> Action<EntityId, WeaponGlow?>?` `0.2.65` — Raised on the server tick thread when the winning server-authoritative held-weapon glow on an entity changes (from...
- `static InvisibleOutlineOf(EntityId player) -> Color?` `1.0.0` — The effective colour requested by the server for this player, including its strength in alpha, or null for no request.
- `static ItemColors(ItemInstanceRef item) -> VisualColors?` `0.2.54` — The tint colours kept on `item` (`Visuals.SetItemColors`), or null when it has none.
- `static ItemDyeChannels(ItemId item) -> int?` `1.0.0` — Number of dye channels in this item's model (0 to 3), or null if the model or its material data cannot be read here...
- `static ItemTint(ItemInstanceRef item) -> Color?` `1.0.0` — The stored whole-model colour and strength, or null.
- `const LineWindCapability = "visuals.line_wind" -> string` `1.0.0` — Capability row for the breeze on swinging lines (`wind` of a model's chains and of a bone set's lines).
- `static LocalOverlayPreview(string key = "") -> OverlayLayer?` `1.0.0` — This mod's preview with `key` on the local player, or null.
- `static ModelColorsAvailable { get; } -> bool` `0.2.74` — True when model colours (`Visuals.ModelColorsCapability`) are available in this process.
- `const ModelColorsCapability = "visuals.model_colors" -> string` `0.2.74` — Capability row for `Visuals.SetModelColors`: on servers (dedicated ones too), which keep the colours and send them...
- `static ModelColorsOf(EntityId entity) -> ShownModelColors?` `0.2.74` — The colours that show on `entity` now, and whether they are the calling mod's; null when nothing is set.
- `static OverlayAvailable { get; } -> bool` `1.0.0` — True when whole-character overlays (`Visuals.OverlayCapability`) are available in this process.
- `const OverlayCapability = "visuals.overlay" -> string` `1.0.0` — Capability row for whole-character overlays (`Visuals.SetOverlay`): on a server (a dedicated server too) they are...
- `static OverlayOf(EntityId entity, string key = "") -> OverlayState?` `1.0.0` — This mod's layer with `key` on `entity`, or null.
- `static OverlaysChanged -> Action<EntityId>?` `1.0.0` — Raised when the layers on an entity change: set, cleared, or gone with the entity or a mod.
- `static OverlaysOf(EntityId entity) -> IReadOnlyList<OverlayState>` `1.0.0` — Every mod's layers on `entity`, the bottom one first; empty when it has none.
- `static Seen(EntityId player, VisualSlot slot) -> SeenGear` `1.0.0` — What a player is seen in, in `slot`, read now: the item (a mod's look before the vanity piece before the armour)...
- `static Set(EntityId entity, VisualOverride entry) -> void` — Sets or clears the calling mod's server-authoritative visual override for one slot on `entity` and syncs any change...
- `static Set(EntityId entity, ReadOnlySpan<VisualOverride> entries) -> void` — Atomically sets or clears a batch of the calling mod's server-authoritative visual overrides on `entity` and syncs...
- `static SetHeldGlow(EntityId entity, WeaponGlow glow) -> void` `0.2.65` — Sets or updates the calling mod's server-authoritative emissive glow on `entity`'s held weapon mesh(es) and...
- `static SetInvisibleOutline(EntityId player, Color tint) -> void` `1.0.0` — While this player is invisible, show them the outline of their own pose.
- `static SetItemColors(ItemInstanceRef item, VisualColors colors) -> void` `0.2.54` — Keeps the three dye colours on one item until `Visuals.ClearItemColors`.
- `static SetItemDye(ItemInstanceRef item, int channel, Color color) -> ItemDyeResult` `1.0.0` — Give this item a dye on channel 0, 1 or 2.
- `static SetItemTint(ItemInstanceRef item, Color tint) -> void` `1.0.0` — Multiply the colour of this held or sheathed weapon or shield on Kiln 1.0 clients.
- `static SetLocalHeldGlowPreview(WeaponGlow glow) -> void` `0.2.65` — Sets a client-only local preview glow on the local player's held weapon.
- `static SetLocalOverlayPreview(OverlayLayer layer) -> void` `1.0.0` — Shows a layer on the local player on this client only (a try-on): it takes the place of this mod's layer with the...
- `static SetLocalPreview(VisualOverride entry) -> void` — Sets or clears a client-only local preview override for one slot on the local player.
- `static SetLocalPreview(ReadOnlySpan<VisualOverride> entries) -> void` — Atomically sets or clears a batch of client-only local preview overrides on the local player.
- `static SetModelColors(EntityId entity, ModelColors colors) -> void` `0.2.74` — Gives one creature's own model a colour and glow of its own, for every player with this Kiln; a game without Kiln...
- `static SetOverlay(EntityId entity, OverlayLayer layer) -> void` `1.0.0` — Draws a mod's own image (or a colour) over everything one character wears and holds: blood, mud, ash, snow.
- `static SetSlotLook(ExtraEquipmentSlot slot, VisualSlot shown, VisualOverrideFlags flags = VisualOverrideFlags.None) -> void` `1.0.0` — Show whatever lies in an extra equipment slot (`Items.RegisterEquipmentSlot`) in `shown`, on every player.
- `static SlotLookOf(ExtraEquipmentSlot slot) -> SlotLook?` `1.0.0` — Where this extra slot's item is shown according to this game's local registrations, or null for no link.
- `static SlotLooks { get; } -> IReadOnlyList<SlotLook>` `1.0.0` — All local links in character sheet order.
- `const SyncCapability = "visuals.sync" -> string` — Capability row for server-to-client visual synchronization (`kiln:visuals` v1).
- `static TryGetModelBounds(GameModelRef model, out Vector3 min, out Vector3 max) -> bool` `0.2.63` — Reads the local bounding box of a prop template's model or an item's icon model before placement.

## VisualSlot `0.2.51` — Equipment, glider or body slot targeted by a visual override (`Visuals`).
enum: Head, UpperBody, Arms, LowerBody, Feet, Shield, MainHand, Glider, Cloak `1.0.0`

## WeaponGlow `0.2.65` — Emissive glow parameters for an entity's held weapon mesh (`Visuals.SetHeldGlow`).
- `WeaponGlow()`
- `WeaponGlow(Color Color, float Intensity = 1.5, float PulseSpeed = 0, float PulseMinFactor = 0.4, bool ClearOnUnequip = true, int Priority = 0)`
- `ClearOnUnequip { get; init; } -> bool` — When `true` (the default), the server automatically clears this glow if the entity unequips or switches away from...
- `Color { get; init; } -> Color` — Tint colour of the glow (RGB channels; alpha is ignored).
- `Deconstruct(out Color Color, out float Intensity, out float PulseSpeed, out float PulseMinFactor, out bool ClearOnUnequip, out int Priority) -> void`
- `Equals(WeaponGlow other) -> bool`
- `Intensity { get; init; } -> float` — Positive HDR radiance scale (default `1.5`; around `1.0` gives a clear enchant sheen, `2.0`-`4.0` drives vivid HDR...
- `static operator !=(WeaponGlow left, WeaponGlow right) -> bool`
- `static operator ==(WeaponGlow left, WeaponGlow right) -> bool`
- `Priority { get; init; } -> int` — Layer priority across mods; higher priority wins (default `0`).
- `PulseMinFactor { get; init; } -> float` — Minimum intensity fraction at the bottom of each pulse cycle, in `[0, 1]` (default `0.4`; ignored when `PulseSpeed`...
- `PulseSpeed { get; init; } -> float` — Pulse frequency in cycles per second (`0` for a steady glow, e.g. `0.75` for a gentle breathing enchant).
- `static Pulsing(Color color, float intensity = 1.5, float pulseSpeed = 0.8, float minFactor = 0.4, bool clearOnUnequip = true, int priority = 0) -> WeaponGlow` — Creates a pulsing held-weapon glow whose intensity breathes smoothly between `intensity * minFactor` and `intensity`.
- `static Steady(Color color, float intensity = 1.5, bool clearOnUnequip = true, int priority = 0) -> WeaponGlow` — Creates a steady (non-pulsing) held-weapon glow.
