# Visuals (Kiln.Visuals)

## CreatureAttachment `0.2.61` — A snapshot of an independent attachment on a creature's rig.
- `DisplayName { get; } -> string` — "Visuals_Sword_01 on HandR": the child's template and its slot.
- `Hide(TimeSpan duration) -> IDisposable` `upcoming` — Asks matching Kiln clients to hide this attachment for the given real time.
- `Model { get; } -> GameModelRef` — The attachment's look: a live model reference bound to this child incarnation (not portable, never saved).
- `Parent { get; } -> EntityRef` — The creature the attachment hangs on (the reference `CreatureAttachments.List` was given).
- `Point { get; } -> string` — The game's slot label on the creature's rig, such as "HandR" or "Generic03".
- `TemplateName { get; } -> string` `upcoming` — The child's template name when the game supplies it, otherwise an empty string.

## CreatureAttachments `0.2.61` — Lists a creature's existing visual attachments (since 0.2.0-dev.33.3).
- `static DisplayName { get; } -> string` — "Creature attachments".
- `static List(EntityRef creature) -> IReadOnlyList<CreatureAttachment>` — Independent rigid attachments in ascending child order, on the hosted server world's tick thread.
- `const ListCapability = "visuals.creature_attachments" -> string` — The capability row of `CreatureAttachments.List`.
- `static ListForHiding(EntityRef creature) -> IReadOnlyList<CreatureAttachment>` `upcoming` — Independent slot children with a dynamic model, including children with their own animation.
- `static TryList(EntityRef creature, out IReadOnlyList<CreatureAttachment> attachments, out string reason) -> bool` — `CreatureAttachments.List` without exceptions for an unsupported or absent creature: false with the reason instead...
- `const VisibilityCapability = "visuals.attachment_visibility" -> string` `upcoming` — Server discovery and timed visibility requests for independent attachment models.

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
- `static Available { get; } -> bool` — True when equipment visual overrides (`Visuals.EquipmentCapability`) are active in this process.
- `static Clear(EntityId entity, VisualSlot slot) -> void` — Clears the calling mod's server-authoritative visual override for `slot` on `entity`, falling back to any...
- `static ClearAll(EntityId entity) -> void` — Clears all of the calling mod's server-authoritative visual overrides on `entity`, leaving other mods' overrides...
- `static ClearAllLocalPreview() -> void` — Clears all of the calling mod's client-only local preview overrides on the local player.
- `static ClearItemColors(ItemInstanceRef item) -> bool` `0.2.54` — Removes the tint colours `Visuals.SetItemColors` kept on `item`; its wearer goes back to the item's dye within a...
- `static ClearLocalPreview(VisualSlot slot) -> void` — Clears the calling mod's client-only local preview override for `slot` on the local player, revealing any underlying...
- `static ColorsAvailable { get; } -> bool` `0.2.54` — True when tint colours (`Visuals.ColorsCapability`) are available in this process.
- `const ColorsCapability = "visuals.colors" -> string` `0.2.54` — Capability row for tint colours (`VisualOverride.Colors`, `Visuals.SetItemColors`): kiln.visuals v2 with its...
- `static Effective(EntityId entity, VisualSlot slot) -> VisualOverride?` — Returns the current effective winning visual override for `slot` on `entity` across all active layers (including...
- `static EffectiveChanged -> Action<EntityId, VisualSlot>?` — Raised on the server tick thread when the winning server-authoritative visual override for an `(entity, slot)` pair...
- `const EquipmentCapability = "visuals.equipment" -> string` — Capability row for equipment visual overrides (`VisualSlot.Head` through `VisualSlot.MainHand`).
- `static GliderAvailable { get; } -> bool` — True when glider visual overrides (`Visuals.GliderCapability`) are active in this process.
- `const GliderCapability = "visuals.glider" -> string` — Capability row for glider visual overrides (`VisualSlot.Glider`).
- `static ItemColors(ItemInstanceRef item) -> VisualColors?` `0.2.54` — The tint colours kept on `item` (`Visuals.SetItemColors`), or null when it has none.
- `static Set(EntityId entity, VisualOverride entry) -> void` — Sets or clears the calling mod's server-authoritative visual override for one slot on `entity` and syncs any change...
- `static Set(EntityId entity, ReadOnlySpan<VisualOverride> entries) -> void` — Atomically sets or clears a batch of the calling mod's server-authoritative visual overrides on `entity` and syncs...
- `static SetItemColors(ItemInstanceRef item, VisualColors colors) -> void` `0.2.54` — Keeps tint colours on one item: whoever wears or holds it (in its armour, vanity, shield or hand slot) is drawn with...
- `static SetLocalPreview(VisualOverride entry) -> void` — Sets or clears a client-only local preview override for one slot on the local player.
- `static SetLocalPreview(ReadOnlySpan<VisualOverride> entries) -> void` — Atomically sets or clears a batch of client-only local preview overrides on the local player.
- `const SyncCapability = "visuals.sync" -> string` — Capability row for server-to-client visual synchronization (`kiln:visuals` v1).
- `static TryGetModelBounds(GameModelRef model, out Vector3 min, out Vector3 max) -> bool` `upcoming` — Reads the local bounding box of a prop template's model or an item's icon model before placement.

## VisualSlot `0.2.51` — Equipment or glider slot targeted by a visual override (`Visuals`).
enum: Head, UpperBody, Arms, LowerBody, Feet, Shield, MainHand, Glider
