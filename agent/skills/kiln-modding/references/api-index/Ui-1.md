# Ui (Kiln.Ui): part 1 of 6

## AmmoEntry `0.2.71` — One row of a `PlayerAmmo` list: the item at a place and the count the game shows next to it.
- `AmmoEntry()`
- `AmmoEntry(int Index, ItemId Item, int Count)`
- `Count { get; init; } -> int` — The count the game shows (its stock, a picture: not inventory authority).
- `DisplayName { get; } -> string` — The item's name for players (`Items.DisplayName`'s chain; never null or empty).
- `Index { get; init; } -> int` — Its place in the list: what `play.SelectAmmo(Index)` picks.
- `Item { get; init; } -> ItemId` — The item (the arrow, the spell, the bait, the material).

## AmmoListContext `0.2.15` — What a list is built for now: handed to a provider of `AmmoList.Provide`, which is asked again whenever any of it changes (`AmmoListContext.Revision`).
- `GameLists(ItemId item) -> bool` — Whether `item` is among `AmmoListContext.GameRows`, the game's rows as last built.
- `GameRows { get; } -> IReadOnlyList<AmmoListRow>` — The game's own rows, in its order, with their counts, as the game last built them (up to 64; a picture, not proof...
- `Held { get; } -> ItemId` — The weapon the list is built for (the bow, the staff); default when the game did not say.
- `Kind { get; } -> AmmoListKind` — The list (one kind).
- `Player { get; } -> EntityId` — The local player.
- `Revision { get; } -> ulong` — Changes whenever the held weapon, the game's own rows or counts, or the session change.
- `Session { get; } -> uint` — The client world session the list belongs to (`Client.ClientWorldSession`).
- `Truncated { get; } -> bool` — Kiln reported that rows were cut at 64 (the game's own list was longer, so `AmmoListContext.GameRows` are its first...

## AmmoListKind `0.2.15` — Which of the HUD's lists (`AmmoList`).
enum: Arrow, Spell

## AmmoListMode `0.2.15` — How a provider's rows go into the game's list.
enum: Append, Replace

## AmmoListOptions `0.2.15` — How `AmmoList.Provide` composes a provider's rows.
- `Mode { get; init; } -> AmmoListMode` — After the game's rows (default) or instead of them.

## AmmoListPick `0.2.15` — The player picked a mod's row the game cannot equip itself (the item is not in the backpack): the game did nothing, so the mod's server half can do the swap.
- `AmmoListPick(AmmoListKind Kind, ItemId Item, int Count)`
- `Count { get; init; } -> int` — The count the row showed (a picture, not inventory authority).
- `Item { get; init; } -> ItemId` — The item of the row the mod provided.
- `Kind { get; init; } -> AmmoListKind` — The list the row was picked in: `AmmoListKind.Arrow` or `AmmoListKind.Spell`.

## AmmoListProvider `0.2.15` — A provider of `AmmoList.Provide`: dispose it to take its rows out (the game's own list shows again once no provider is left).
- `Active { get; } -> bool` — False once disposed or its mod unloaded.
- `Dispose() -> void` — Takes the rows out at the next UI frame.
- `Kinds { get; } -> AmmoListKind` — The lists it provides rows for.
- `Mode { get; } -> AmmoListMode` — Its mode.
- `Refresh() -> void` — Asks for the rows again at the next UI frame: for rows that depend on the mod's own data (what its server sent)...

## AmmoListRow `0.2.15` — A row of an ammunition or spell list: the item and the count shown next to it (a picture: the count is not inventory).
- `AmmoListRow()`
- `AmmoListRow(ItemId Item, int Count)`
- `Count { get; init; } -> int` — The number shown next to it, a picture, not inventory; a negative count shows as 0.
- `Item { get; init; } -> ItemId` — The item the row shows.

## BuildCursor `0.2.44` — A mod's target for the game's own building cursor: while a session has one, the hammer's shapes and a held prop are placed at that world position and surface normal...
- `static Available { get; } -> bool` — Sessions can begin here (capability `client.build_cursor`).
- `static Begin(BuildCursorOptions? options = null) -> BuildCursorSession` — Begins a building cursor session for the calling mod, without a target yet (the game's own hit is used until...
- `const Capability = "client.build_cursor" -> string` — The capability row: available on a game client whose build has the game's cursor query verified (hooked at the first...

## BuildCursorEnd `0.2.44` — Why a building cursor session ended (`BuildCursorSession.Ended`).
enum: None, Closed, GameMenu, Death, World, Unloaded, Fault

## BuildCursorOptions `0.2.44` — How `BuildCursor.Begin` begins a session.
- `DisplayName { get; init; } -> string?` — A name for kiln.log and the refusals of other sessions; null or empty: the mod's id.
- `OnEnd { get; init; } -> Action<BuildCursorEnd>?` — Once, when the session ends, with the reason, on the thread that ended it (as the mod; not for...

## BuildCursorSession `0.2.44` — A building cursor session (`BuildCursor.Begin`): while it has a target, the game's building cursor aims there.
- `Active { get; } -> bool` — It began and has not ended.
- `Applied { get; } -> ulong` — The game's cursor steps that took this session's target so far (0 when it never began).
- `ClearTarget() -> void` — Takes the target away: the game's own hit under the crosshair is used again; the session stays.
- `DisplayName { get; } -> string` — Its name: `BuildCursorOptions.DisplayName`, else the mod's id.
- `Dispose() -> void` — Ends the session (`BuildCursorEnd.Closed`); the game's own hit is used again.
- `Ended { get; } -> BuildCursorEnd` — Why it ended; `BuildCursorEnd.None` while active or when it never began.
- `Ok { get; } -> bool` — The session began.
- `Reason { get; } -> string?` — Why it did not begin; null when `BuildCursorSession.Ok`.
- `SetTarget(WorldPosition position, Vector3 normal) -> bool` — Aims the building cursor at `position` with surface normal `normal`.
- `SetTargetWithMaterial(WorldPosition position, Vector3 normal, byte? material) -> bool` `0.2.57` — Aims the building cursor at a surface with an explicit or automatic voxel material for placements such as seedlings.
- `Target { get; } -> WorldPosition?` — The target's world position while one is set; null otherwise (the game's own hit is used).
- `TargetNormal { get; } -> Vector3?` — The target's surface normal (unit length) while one is set; null otherwise.

## CameraPhotoReading `1.0.0` — A camera photo request and the last stamped picture still on this texture.
- `Detail { get; init; } -> string` — The awaited step or a short explanation of the result.
- `DisplayName { get; } -> string` — A short name for the current state.
- `ElapsedMilliseconds { get; init; } -> uint` — Milliseconds since admission, frozen when the request ends.
- `Frames { get; init; } -> uint` — Consecutive complete frames with the requested camera and visibility.
- `Generation { get; init; } -> ulong` — The number to pass to `RenderTexture.CancelCameraPhoto`, or zero if no request started.
- `Lease { get; init; } -> CameraLease` — The requested local camera lease.
- `Picture { get; init; } -> CameraPhotoStamp?` — The displayed picture's stamp.
- `ReadyMilliseconds { get; init; } -> uint` — Milliseconds in this run of complete frames.
- `Reason { get; init; } -> CameraPhotoReason` — Why a request was refused or ended early.
- `Revision { get; init; } -> ulong` — The requested revision.
- `State { get; init; } -> PhotoState` — The request's progress or final result.

## CameraPhotoReason `1.0.0` — Why a camera photo could not start or finish.
enum: None, Unavailable, Busy, RevisionChanged, DrawMismatch, NoWorldSource, Timeout, Cancelled

## CameraPhotoStamp `1.0.0` — The camera that drew the picture currently on the texture.
- `Area { get; init; } -> RenderCaptureArea` — The part of the view copied into the texture.
- `AspectRatio { get; init; } -> float` — Width divided by height before the crop.
- `FarPlane { get; init; } -> float` — Far clip distance in metres.
- `FieldOfViewDegrees { get; init; } -> float` — Vertical field of view in degrees.
- `Frame { get; init; } -> ulong` — The visual camera frame, in the same sequence as `CameraVisualSnapshot.Frame`.
- `HideLocal { get; init; } -> bool` — Whether Kiln requested hiding the local player for this picture.
- `Lease { get; init; } -> CameraLease` — The local camera lease that drew this picture.
- `NearPlane { get; init; } -> float` — Near clip distance in metres.
- `Pose { get; init; } -> CameraPose` — The rendered world position and rotation.
- `Revision { get; init; } -> ulong` — The applied revision of that lease.

## CraftingMenuAddition — A tab or subcategory Kiln added to the game's crafting menu.
- `DisplayName { get; } -> string` `0.2.71` — Its name for players: `CraftingMenuAddition.Label` in the game's language; never null or empty ("Mod tab" or "Mod...
- `Dispose() -> void` — Takes it out of the menu (the menu shows the change when it next rebuilds its lists: reopen it).
- `InTab { get; } -> CraftingMenuAddition?` `0.2.71` — The tab it was added to with `Crafting.AddSubcategoryTo` (it stays in that tab, and goes when the tab is disposed)...
- `IsTab { get; } -> bool` — True for a tab, false for a subcategory.
- `Label { get; } -> UiText` `0.2.71` — Its label, as given.
- `Recipes { get; } -> IReadOnlyList<uint>` `0.2.71` — The recipe ids it lists, as given (each once, in their first order).
- `Workshop { get; } -> uint` — The `keen::WorkshopId` of the station whose menu it was added to.

## CraftingMenuSubcategory `0.2.71` — A list (subcategory) of a crafting menu tab: the game heads it "Tab - Subcategory" (`CraftingMenuTab.Subcategories`).
- `CraftingMenuSubcategory(int Index, Guid Id, GameLabel Label, string? Mod)`
- `DisplayName { get; } -> string` — The heading's name for players (`GameLabel.DisplayName` of `CraftingMenuSubcategory.Label`; never null or empty).
- `Id { get; init; } -> Guid` — Its GUID in the menu's data (`FbUiCraftingRecipeSet.recipeSetId`; `Guid.Empty` for a tab's unnamed list): the...
- `Index { get; init; } -> int` — Its place in the tab.
- `Label { get; init; } -> GameLabel` — Its heading in the language asked: the game's text, or a mod's; for an unnamed list the game's "Unassorted".
- `Mod { get; init; } -> string?` — The id of the mod that added it (a mod's tab's unnamed list: that mod's); `"kiln"` for one Kiln or a native plugin...

## CraftingMenuTab `0.2.71` — A tab of a workshop's crafting menu, as the menu shows it once it rebuilds its lists: the game's tabs, then those mods added in the order they were added...
- `CraftingMenuTab(uint Workshop, int Index, Guid Group, GameLabel Label, string? Mod, IReadOnlyList<CraftingMenuSubcategory> Subcategories)`
- `DisplayName { get; } -> string` — The tab's name for players (`GameLabel.DisplayName` of `CraftingMenuTab.Label`; never null or empty).
- `Group { get; init; } -> Guid` — Its GUID in the menu's data (`FbUiCraftingRecipeGroup.groupId`): for the game's tabs the one...
- `Index { get; init; } -> int` — Its place in the menu: the `tab Crafting.AddSubcategory` takes.
- `IsGame { get; } -> bool` — One of the game's own tabs.
- `Label { get; init; } -> GameLabel` — Its label in the language asked: the game's text for the game's tabs (Kiln's English word while it is not there...
- `Mod { get; init; } -> string?` — The id of the mod that added it; `"kiln"` for one Kiln or a native plugin added; null for the game's own.
- `Subcategories { get; init; } -> IReadOnlyList<CraftingMenuSubcategory>` — Its lists (the headings under it), in the menu's order.
- `Workshop { get; init; } -> uint` — The workshop whose menu it is (`keen::WorkshopId`; 0: the player's own crafting).

## CraftingPanelAnchor — Where a crafting panel sits.
enum: Right, Left, Bottom

## CraftingPanelOptions — Options of a crafting panel.
- `Anchor { get; init; } -> CraftingPanelAnchor` — Where the panel sits.
- `AtFactories { get; init; } -> bool` `0.2.7` — Also show at a production station's screen (a kiln, smelter, loom, seed bed: `CraftingScreen.IsFactory`), with its...
- `Interactive { get; init; } -> bool` — Buttons in the panel take the mouse while it is over the panel.
- `Style { get; init; } -> UiStyle` — The panel's look; `UiStyle.Player` by default (the game's look unless the player chose another; before...
- `Theme { get; init; } -> UiTheme?` `0.2.8` — Your own theme for the panel (`Themes.Define`), over `CraftingPanelOptions.Style`.
- `When { get; init; } -> Func<CraftingScreen, bool>?` — Show only when this returns true (e.g. one workshop); null = every crafting menu.
- `Width { get; init; } -> float` — Width in pixels at scale 1 (height fits the contents).

## CraftingScreen — A crafting menu that is open, or (since 0.2.0-dev.29.15) a production station's screen (`CraftingScreen.IsFactory`).
- `CraftingScreen()`
- `CraftingScreen(bool AtStation, uint Workshop, uint Recipe, bool Journal)`
- `AtStation { get; init; } -> bool` — A crafting station's menu (workbench, forge, an NPC's, a kiln's...); false for the player's own.
- `IsFactory { get; init; } -> bool` `0.2.7` — A production station's screen (keen::HudScreenType FactoryCrafting: a kiln, smelter, loom, seed bed...): the game...
- `Journal { get; init; } -> bool` — The journal's recipe book.
- `Recipe { get; init; } -> uint` — The recipe id selected in the menu, 0 = none (always 0 on a factory screen).
- `Station { get; init; } -> EntityId` `0.2.7` — On a factory screen, the station's entity: the entity the game's screen is about (play data +0x2c50).
- `Workshop { get; init; } -> uint` — keen::WorkshopId of the menu (the station's kind, e.g. the Workbench 0x4da88f73; 0 = the player's own crafting).

## DamageLabel `0.2.53` — Floating hit-modifier label drawn alongside a damage number or above a target's health bar.
enum: Critical, Effective, Backstab, SkillShot, Resisted

## DamageNumberEvent `0.2.51` — One floating damage number (or health resource-change number) about to be laid out and drawn on this client (`DamageNumbers.Subscribe`).
- `Amount { get; } -> uint` — Absolute displayed magnitude (`|HealthChange|`).
- `AttackCategory { get; } -> byte` — The engine's `keen::impact::AttackCategoryMask`.
- `Attacker { get; } -> EntityId` — Root attacker entity (`EntityId.None` if unknown or resource change).
- `Color { get; set; } -> Color?` — Replacement RGBA colour (`null` keeps the game's own colour).
- `DamageTypes { get; } -> ushort` — Bitmask of `DamageType` bits (`1 << (int)type`).
- `DisplayName { get; } -> string` — The current text (or formatted `DamageNumberEvent.Amount` if empty); never null.
- `Flags { get; } -> HitFlags` — Hit flags (`keen::ecs::HitEventFlags`).
- `GameInstanceId { get; } -> ulong` — The game's monotonic hit-number identifier, or 0 when `DamageNumberEvent.IsResourceChange` is true.
- `GetLabelColor(DamageLabel label) -> Color?` `0.2.53` — Gets the custom colour set for `label` on this hit, or `null` if unchanged.
- `GetLabelText(DamageLabel label) -> string?` `0.2.53` — Gets the replacement text set for `label` on this hit, or `null` if the game's default text is used.
- `HasDamageType(DamageType type) -> bool` — Whether `type` is set in `DamageNumberEvent.DamageTypes`.
- `HasLabel(DamageLabel label) -> bool` `0.2.53` — Whether `DamageNumberEvent.Flags` enables the given hit-modifier `label`.
- `HealthChange { get; } -> int` — Signed health delta from the game's hit event (negative for damage, positive for healing).
- `Hide { get; set; } -> bool` — Set to `true` to suppress drawing the game's floating damage number itself; use `DamageNumberEvent.HideLabels` or...
- `HideLabel(DamageLabel label, bool hide = true) -> void` `0.2.53` — Hides or shows a specific hit-modifier `label` for this hit.
- `HideLabels { get; set; } -> bool` `0.2.53` — Set to `true` to suppress all floating hit-modifier labels (`DamageLabel`) for this hit without altering the damage...
- `Id { get; } -> ulong` — Stable per-number identifier across frames of this number's lifetime (never 0).
- `ImpactId { get; } -> uint` — The engine's `keen::impact::ImpactId` (0 when unknown or resource change).
- `IsBackstab { get; } -> bool` — Whether `DamageNumberEvent.Flags` includes `HitFlags.Backstab`.
- `IsBlocked { get; } -> bool` — Whether `DamageNumberEvent.Flags` includes `HitFlags.Blocked`.
- `IsCritical { get; } -> bool` — Whether `DamageNumberEvent.Flags` includes `HitFlags.Crit`.
- `IsHealing { get; } -> bool` — Whether `DamageNumberEvent.Flags` includes `HitFlags.Healing`.
- `IsImmune { get; } -> bool` — True on the game's Immune / Ineffective draw path.
- `IsIneffective { get; } -> bool` — Whether `DamageNumberEvent.Flags` includes `HitFlags.Ineffective`.
- `IsKillingBlow { get; } -> bool` — Whether `DamageNumberEvent.Flags` includes `HitFlags.KillingBlow`.
- `IsLabelHidden(DamageLabel label) -> bool` `0.2.53` — Whether a handler has hidden `label` on this hit.
- `IsParried { get; } -> bool` — Whether `DamageNumberEvent.Flags` includes `HitFlags.Parried`.
- `IsResisted { get; } -> bool` `0.2.53` — Whether `DamageNumberEvent.Flags` includes `HitFlags.Resistance`.
- `IsResourceChange { get; } -> bool` — True when this number came from a passive `ResourceChangeEvent` rather than a `HitEvent`.
- `IsSkillShot { get; } -> bool` `0.2.53` — Whether `DamageNumberEvent.Flags` includes `HitFlags.SkillShot`.
- `IsWeakspot { get; } -> bool` — Whether `DamageNumberEvent.Flags` includes `HitFlags.Weakspot`.
- `OriginalText { get; } -> string` — Text formatted by the game before any handler edited it (for example `"142"` or `"Immune"`).
- `Part { get; } -> EntityId` — Entity hit directly (weakspot or body part; equals `DamageNumberEvent.Target` otherwise).
- `Reaction { get; } -> HitReaction` — Hit reaction strength from the hit event.
- `SetLabelColor(DamageLabel label, Color? color) -> void` `0.2.53` — Overrides the RGBA colour of `label` for this hit (`null` keeps the game's colour).
- `SetLabelText(DamageLabel label, string? text) -> void` `0.2.53` — Replaces the text of `label` for this hit (at most 128 UTF-8 bytes, no NUL).
- `Source { get; } -> EntityId` — Direct source entity: weapon, projectile, spell or attacker.
- `Target { get; } -> EntityId` — Root target entity whose health changed (or hit target when no root target exists).
- `Text { get; set; } -> string` — Text to display (starts as `DamageNumberEvent.OriginalText`; at most 128 UTF-8 bytes, no NUL).
- `WeaponCategory { get; } -> uint` — The engine's `keen::WeaponCategoryId` (0 when unknown or resource change).
- `WorldPosition { get; } -> WorldPosition` — World position of the hit in metres (`default` when `DamageNumberEvent.IsResourceChange` is true).

## DamageNumberSnapshot `0.2.51` — One live floating damage number from the last completed UI frame (`DamageNumbers.Live`).
- `AgeSeconds { get; } -> float` — Elapsed animation age in seconds, clamped to `[0, DurationSeconds]`.
- `Alpha { get; } -> float` — Game animation opacity in `[0, 1]` (before any custom `DamageNumberSnapshot.Color` alpha scaling).
- `Amount { get; } -> uint` — Absolute displayed magnitude (`|HealthChange|`).
- `AttackCategory { get; } -> byte` — The engine's `keen::impact::AttackCategoryMask`.
- `Attacker { get; } -> EntityId` — Root attacker entity.
- `CanvasPosition { get; } -> Vector2` — Current centre position in game UI canvas units (`1920x1080` baseline).
- `Color { get; } -> Color?` — Custom colour set by a handler, or `null` when using the game's colour.
- `DamageTypes { get; } -> ushort` — Bitmask of `DamageType` bits.
- `DisplayName { get; } -> string` — Displayed text, or `DamageNumberSnapshot.Amount` formatted as decimal if empty; never null.
- `DurationSeconds { get; } -> float` — Total animation lifetime in seconds (normally `1.1` s, or `0.65` s on Immune/Ineffective).
- `Flags { get; } -> HitFlags` — Hit flags (`keen::ecs::HitEventFlags`).
- `GameInstanceId { get; } -> ulong` — The game's monotonic hit-number identifier, or 0 for `DamageNumberSnapshot.IsResourceChange`.
- `HasDamageType(DamageType type) -> bool` — Whether `type` is set in `DamageNumberSnapshot.DamageTypes`.
- `HealthChange { get; } -> int` — Signed health delta.
- `Hidden { get; } -> bool` — True when suppressed by `DamageNumbers.Hidden` or a handler's `Hide`.
- `Id { get; } -> ulong` — Stable per-number identifier matching `DamageNumberEvent.Id`.
- `ImpactId { get; } -> uint` — The engine's `keen::impact::ImpactId`.
- `IsImmune { get; } -> bool` — True on the game's Immune / Ineffective draw path.
- `IsResourceChange { get; } -> bool` — True when from a passive `ResourceChangeEvent`.
- `Part { get; } -> EntityId` — Entity hit directly (weakspot or body part).
- `Reaction { get; } -> HitReaction` — Hit reaction strength.
- `Scale { get; } -> float` — Game animation scale multiplier.
- `ScreenPosition { get; } -> Vector2` — Current centre position in swapchain pixels (`0,0` if UI metrics were unavailable).
- `Source { get; } -> EntityId` — Direct source entity.
- `Target { get; } -> EntityId` — Root target entity.
- `Text { get; } -> string` — Displayed text (custom text if edited by a handler, else the game's formatted text).
- `WeaponCategory { get; } -> uint` — The engine's `keen::WeaponCategoryId`.
- `WorldPosition { get; } -> WorldPosition` — World position of the hit in metres.

## DockSide `0.2.23` — Which side of the other window a docked window sits on (`UiWindow.DockTo`).
enum: Left, Right, Top, Bottom

## EnemyBarKind `0.2.53` — Category recorded by the game client on a cached overhead entity health widget.
enum: Friendly, Hostile, Boss, Neutral, Pacified, Tamed, Wildlife

## EnemyBarSnapshot `0.2.53` — Read-only double-buffered snapshot of one enemy's overhead widget during the most recent UI frame, captured before any mod hide override skips drawing so mods can...
- `Alpha { get; } -> float` — Computed widget opacity in `0..1` before mod suppression.
- `CanvasPosition { get; } -> Vector2` — Anchor position in the game's UI canvas coordinate space.
- `DisplayName { get; } -> string` — Readable summary for tools and logs.
- `Entity { get; } -> EntityId` — Client entity id of the enemy (or explicitly hidden entity).
- `Health { get; } -> int` — Current health rendered on the widget.
- `IsClamped { get; } -> bool` — True when Enshrouded clamped this anchor to the viewport edge.
- `IsHiddenByGame { get; } -> bool` — True when the player's own game HUD setting hid this bar.
- `IsHiddenByMod { get; } -> bool` — True when a Kiln mod hid this widget (globally via `EnemyBars.Hidden` or via `EnemyBars.Hide`).
- `IsHostile { get; } -> bool` — True when the widget belongs to the hostile health-bar group (`EnemyBarKind.Hostile`, `EnemyBarKind.Neutral`, or...
- `IsVisible { get; } -> bool` — True when neither the game nor any mod suppressed drawing this frame.
- `Kind { get; } -> EnemyBarKind` — Widget category reported by Enshrouded.
- `Level { get; } -> int` — Entity level shown on the level badge (`0` if none).
- `MaxHealth { get; } -> int` — Maximum health rendered on the widget.
- `Scale { get; } -> float` — Combined scale multiplier (game HUD scale times per-widget scale).
- `ScreenPosition { get; } -> Vector2` — Pixel position on the screen window, converted using the active UI frame viewport and PPU scale.

## EntityScreenKind `0.2.35` — A game screen about an entity that `Ui.OpenEntityScreen` opens for the local player: the screen the game opens itself when the player talks to that NPC or uses that...
enum: NpcCrafting, StationCrafting, StorageChest `0.2.36`, Factory `0.2.36`, FlameAltar `0.2.36`, AltarUpgrade `0.2.45`, FlameUpgrade `0.2.45`, AltarDeactivate `0.2.45`, AltarReskill `0.2.45`, AltarItemPickup `0.2.45`

## EntityScreenNavEnd `0.2.44` — Why a navigation session ended (`EntityScreenSession.EndReason`).
enum: None, Closed, NotShown, WorldChanged, ByMod, Unavailable, Failed

## EntityScreenNavEntry `0.2.44` — One entry of a navigation session's bar (`Ui.OpenEntityScreenSession`): its label, drawn by the game in the crafting screen's top bar with the game's look.
- `EntityScreenNavEntry(UiText label)` — An entry with this label.
- `DisplayName { get; } -> string` — The label in the game's language now; never null.
- `Label { get; } -> UiText` — The label, in the game's text language when shown (it follows a language change).

## EntityScreenOpenResult `0.2.35` — What `Ui.OpenEntityScreen` did.
- `EntityScreenOpenResult(EntityId Target, EntityScreenKind Screen, EntityScreenRefusal Refusal, string Message)`
- `Message { get; init; } -> string` — kiln-core's words for the refusal; empty when it opened.
- `Ok { get; } -> bool` — True when the game shows the screen (the same as `EntityScreenOpenResult.Opened`).
- `Opened { get; } -> bool` — True when the game shows the screen about `EntityScreenOpenResult.Target`.
- `Reason { get; } -> string?` — Why it did not open, in words; null when `EntityScreenOpenResult.Ok`.
- `Refusal { get; init; } -> EntityScreenRefusal` — Why the game did not show it; `EntityScreenRefusal.None` when it did.
- `Screen { get; init; } -> EntityScreenKind` — The screen asked for.
- `ServerConfirmed { get; } -> bool` `0.2.45` — True when the server checked this open and said yes before the game showed it: always for an opened chest, factory...
- `Target { get; init; } -> EntityId` — The entity it was about.

## EntityScreenRefusal `0.2.35` — Why the game did not show the screen (`EntityScreenOpenResult.Refusal`).
enum: None, NotInWorld, WorldChanged, HudHidden, NoUpdate, TargetGone, NoWorkshop, Replaced, NotSeen, Busy, NoInventory `0.2.36`, NotInStationBase `0.2.36`, NotAnAltar `0.2.36`, NoPermission `0.2.36`, Locked `0.2.36`, NotOffered `0.2.36`, ServerMissing `0.2.36`, NotConfirmed `0.2.36`, NoCraftingMenu `0.2.39`, Protected `0.2.45`, ModUnloaded `1.0.0`

## EntityScreenSession `0.2.44` — A mod's navigation session over an NPC's or a station's crafting screen (`Ui.OpenEntityScreenSession`): the mod's `EntityScreenSession.Entries` in the screen's top...
- `DisplayName { get; } -> string` — The session in words, for a log; never null.
- `Dispose() -> void` — The same as `EntityScreenSession.End`.
- `End() -> void` — Ends the session: the game's own bar is back at the next UI frame (the screen stays up); `EntityScreenSession.Ended`...
- `Ended -> Action<EntityScreenSession>?` — The session ended (`EntityScreenSession.EndReason`); the game's own bar is back.
- `EndMessage { get; } -> string` — kiln-core's words for `EntityScreenSession.EndReason`; empty while open.
- `EndReason { get; } -> EntityScreenNavEnd` — Why the session ended; `EntityScreenNavEnd.None` while it is open.
- `Entries { get; } -> IReadOnlyList<EntityScreenNavEntry>` — The entries shown, in order.
- `IsOpen { get; } -> bool` — True until the session ends or the mod ended it.
- `IsShown { get; } -> bool` — True once the session's screen showed (the game draws the entries).
- `Screen { get; } -> EntityScreenKind` — The session's screen now: `EntityScreenKind.NpcCrafting` or `EntityScreenKind.StationCrafting` (it follows...
- `Selected { get; } -> int` — The index in `EntityScreenSession.Entries` of the entry selected now: the player's last pick, or what the mod set.
- `SelectionChanged -> Action<EntityScreenSession>?` — The player picked an entry with the game's navigation (Q/E, LB/RB or the mouse): `EntityScreenSession.Selected` is...
- `SetEntries(IReadOnlyList<EntityScreenNavEntry> entries, int selected = 0) -> void` — Shows `entries` with `selected` selected from the next UI frame (no `EntityScreenSession.SelectionChanged` for it).
- `Shown -> Action<EntityScreenSession>?` — The session's screen showed: the game draws the entries from now.
- `SwitchTo(EntityId target, EntityScreenKind screen, CancellationToken cancellationToken = default(CancellationToken)) -> Task<EntityScreenOpenResult>` — Switches the session's screen to `screen` about `target`, as `Ui.OpenEntityScreen` does: the session follows the...
- `Target { get; } -> EntityId` — The entity the session's screen is about now (it follows `EntityScreenSession.SwitchTo`).

## EntityScreenSessionResult `0.2.44` — What `Ui.OpenEntityScreenSession` did: `EntityScreenSessionResult.Session` when the game shows the screen with the mod's entries; otherwise null and...
- `DisplayName { get; } -> string` — The session in words, for a log; never null.
- `Ok { get; } -> bool` — True when the session is open over the shown screen.
- `Open { get; } -> EntityScreenOpenResult` — The screen's open: `EntityScreenOpenResult.Refusal` says why it did not; `EntityScreenRefusal.Busy` when another...
- `Reason { get; } -> string?` — Why not, in words; null when `EntityScreenSessionResult.Ok`.
- `Session { get; } -> EntityScreenSession?` — The open session; null when the screen did not open (or another session is open).

## FrameCost `1.0.0` — What one finished frame of the game cost (`Render.ReadFrameCost`).
- `FrameCost()`
- `FrameCost(bool Ready, long Frame, TimeSpan? Graphics, TimeSpan Pictures, TimeSpan Copies, TimeSpan Meshes, TimeSpan Views, string Detail)`
- `Copies { get; init; } -> TimeSpan` — Processor time in Kiln, recording the copies of those pictures.
- `Detail { get; init; } -> string` — Why a number is missing, in words; empty when none is.
- `Frame { get; init; } -> long` — The game's number of that frame, the count of `Render.GpuFrames`.
- `Graphics { get; init; } -> TimeSpan?` — The whole frame's work on the graphics card, by the game's own time stamps.
- `KilnTotal { get; } -> TimeSpan` — Kiln's processor time, all four parts together.
- `Meshes { get; init; } -> TimeSpan` — Processor time in Kiln, drawing mods' meshes (`Render.DrawMesh`).
- `Pictures { get; init; } -> TimeSpan` — Processor time in Kiln, handing over pictures of the world (`RenderTexture.CaptureWorld`).
- `Ready { get; init; } -> bool` — A frame has been measured.
- `Views { get; init; } -> TimeSpan` — Processor time in Kiln, running second views of the world, without the game's own drawing of them.

## GameBinding `1.0.0` — What one action is bound to in the game's own controls (`GameUserSettings.TryGetBinding`).
- `GameBinding(GameAction Action, IReadOnlyList<KeyChord>? Keys, PadButtons? Pad)`
- `Action { get; init; } -> GameAction` — The action, as `GameInput` names it.
- `DisplayName { get; } -> string` — The keys, to show in a hint: "E", "Left mouse button or F", "not bound", or "unknown".
- `Keys { get; init; } -> IReadOnlyList<KeyChord>?` — The keys and mouse buttons (up to two; the left and right mouse buttons are virtual keys 1 and 2); empty when the...
- `Pad { get; init; } -> PadButtons?` — The controller buttons; null when this client does not know them: the game's controller presets are not in its...

## GameCompassGlyph `0.2.41` — A compass mark's shape (`GameCompassMark.Glyph`).
enum: Star, Diamond, Dot

## GameCompassMark `0.2.41` — A mark of a mod on the game's own compass (`GameCompass`).
- `GameCompassMark(WorldPosition position)` — A mark at this world position.
- `Color { get; init; } -> Color` — The mark's colour (the game's star art is tinted with it).
- `DisplayName { get; } -> string` — `GameCompassMark.Label`, or "Compass mark"; never null.
- `Glyph { get; init; } -> GameCompassGlyph` — The mark's shape where `GameCompassMark.Image` is null.
- `Image { get; init; } -> UiImage?` — A picture of your own instead of `GameCompassMark.Glyph` (tinted with `GameCompassMark.Color`).
- `Label { get; init; } -> string?` — What the mark is, for Kiln's tools and logs (not drawn).
- `MaxDistance { get; init; } -> float` — Only within this many metres of the camera's pivot; 0 (the default): at any distance.
- `Position { get; } -> WorldPosition` — Where the mark points to: its bearing from the camera's pivot (the character in third person).
- `Size { get; init; } -> float` — The mark's size in the game's UI units (a pixel of a 1920x1080 screen; it scales with the game's UI).

## GameCompassPlace `0.2.41` — Where a world position sits on the game's compass this frame (`GameCompass.TryPlace`).
- `GameCompassPlace()`
- `GameCompassPlace(Vector2 Center, float Bearing, float PixelsPerUnit)`
- `Bearing { get; init; } -> float` — Radians from the view's heading: negative left, positive right.
- `Center { get; init; } -> Vector2` — The point on the compass in screen pixels.
- `PixelsPerUnit { get; init; } -> float` — Screen pixels per game UI unit this frame (multiply a size in UI units by it).

## GameHint `0.2.41` — One entry of a mod in the game's key-hint bar (`GameHints`): a key cap or controller glyph and a label, drawn by the game like its own entries.
- `GameHint(UiText label)` — An entry with this label.
- `Binding { get; init; } -> KeyBinding?` — A key binding whose key the entry shows, followed as the player rebinds it: its keyboard key goes to the keyboard...
- `DisplayName { get; } -> string` — The label in the game's language now; never null.
- `Key { get; init; } -> KeyChord` — The keyboard key or mouse button the game draws while the player uses the keyboard and mouse: a key with Ctrl, Shift...
- `Label { get; } -> UiText` — The text beside the glyph: literal (not a localization key), one per game language if you like (`UiText.Of`).
- `OnItemCard { get; init; } -> bool` `1.0.0` — Also show this hint on the item's card and chest rows while a nonempty inventory slot is pointed at.
- `Order { get; init; } -> int` — Kiln's entries are ordered by this (lower first, then in the order they were set).
- `Pad { get; init; } -> KeyChord` — The controller button the game draws while the player uses a controller ("Pad:A", "Pad:LB+X": at most three held...
- `Screens { get; init; } -> IReadOnlyList<HudScreen>?` — The game's screens the entry shows on (`GameScreen.Hud`); null or empty: every screen with a hint bar.
- `When { get; init; } -> Func<GameScreen, bool>?` — Shows the entry only while this answers true (called on the game's UI thread once a UI frame while the screen...

## GameHudPart `0.2.59` — The game's play HUD parts and the hide-only map edge (`GameHud`).
enum: Vitals, Buffs, Hotbar, Compass, Shroud, Quests, Oxygen, Loot, Boss, Crosshair, Chat, Notifications, Multitool, StaminaRing `0.2.80`, MapEdge `1.0.0`, ShroudMessage `1.0.0`

## GameHudPartInfo `0.2.59` — One of the game's own HUD parts as `GameHud.Parts` reports it.
- `DisplayName { get; } -> string` — The part's name for players, in Kiln's language: "Hotbar", "Quest tracker".
- `Drawn { get; } -> bool` — The part was drawn in the latest completed UI frame.
- `GameRect { get; } -> UiRect` — The rectangle the game laid the part out at, in UI units (the game's 1080-high canvas: one unit is a pixel of a...
- `IsHidden { get; } -> bool` — The part is hidden on purpose, by the player's layout or by a mod's `GameHud.Hide`.
- `Name { get; } -> string` — The part's word as the game page and the layout file know it: `"vitals"`, `"hotbar"`.
- `Part { get; } -> GameHudPart` — Which part.
- `ScreenRect { get; } -> UiRect?` — The rectangle where the part is placed now, in display pixels, with the player's layout applied (and an open...
- `Seen { get; } -> bool` — The game has opened the part's scope since Kiln hooked the HUD: the part exists on this build and screen.

## GameHudResult `0.2.41` — The answer of `GameHints.Set` and `GameCompass.Set`.
- `GameHudResult()`
- `GameHudResult(bool Ok, string Reason)`
- `Ok { get; init; } -> bool` — The entry or mark is kept (it shows where its conditions hold).
- `Reason { get; init; } -> string` — Why not, in plain words; empty when `Ok`.

## GameInputAmmo `0.2.71` — The ammunition list's reads and the pick by item: `GameInput.Ammo`, `GameInput.AmmoOf(kind)`, `play.Ammo` and `play.SelectAmmoItem(item)`.
Extension members (C# 14): call them on the receiver (`GameInput.X`, `GameInputPlayer.X`), not on `GameInputAmmo`.
- `GameInputPlayer.Ammo { get; } -> PlayerAmmo` — The list the game shows for the local player's item in hand, in its own order: entry `[i]` is what...
- `GameInput.Ammo { get; } -> PlayerAmmo` — The list the game shows for the local player's item in hand, in its own order: entry `[i]` is what...
- `GameInput.AmmoOf(AmmoKinds kind) -> PlayerAmmo` — One list by its kind, whatever is in hand (the arrows while the player holds a staff): as the game last built it.
- `GameInputPlayer.SelectAmmoItem(ItemId item) -> Task<GameInputResult>` — Chooses `item` in the list the game shows for the item in hand: its place in `play.Ammo` now, as...

## GameInputChannels `1.0.0` — What a `GameInputShare` takes from the game.
enum: None, LeftStick, RightStick, LeftTrigger, RightTrigger, MouseLook, Controller, Mouse, Movement

## GameInputFilter `1.0.0` — What the game gets instead of the player's input, for the channels a share takes.
- `Equals(GameInputFilter other) -> bool`
- `LeftStick { get; init; } -> Vector2` — The left stick, right and up positive, each -1..1.
- `LeftTrigger { get; init; } -> float` — The left trigger, 0..1.
- `MouseLook { get; init; } -> float` — The scale of the mouse motion that turns the camera, 0..4: 0 holds it, 1 leaves it as it is.
- `Movement { get; init; } -> Vector2` — The movement, right and forward (from where the camera looks) positive, each -1..1: zero stands still.
- `static operator !=(GameInputFilter left, GameInputFilter right) -> bool`
- `static operator ==(GameInputFilter left, GameInputFilter right) -> bool`
- `RightStick { get; init; } -> Vector2` — The right stick, right and up positive, each -1..1.
- `RightTrigger { get; init; } -> float` — The right trigger, 0..1.

## GameInputShare `1.0.0` — One live share (`GameInput.Share`).
- `Active { get; } -> bool` — It began and has not ended.
- `DisplayName { get; } -> string` — What it is for.
- `Dispose() -> void` — Gives the input back (`GameInputShareEnd.Closed`).
- `Ended { get; } -> GameInputShareEnd` — Why it ended; `GameInputShareEnd.None` while it is active or when it never began.
- `Filter { get; } -> GameInputFilter` — What it gives the game for them.
- `Ok { get; } -> bool` — The input was taken.
- `Reason { get; } -> string?` — Why it did not begin; null when `GameInputShare.Ok`.
- `Set(GameInputChannels take, GameInputFilter filter) -> bool` — New channels and values; the share keeps its place (a newer one still wins).
- `Set(GameInputFilter filter) -> bool` — New values for the channels it takes.
- `Take { get; } -> GameInputChannels` — The channels it takes.

## GameInputShareEnd `1.0.0` — Why a `GameInputShare` ended (`GameInputShare.Ended`).
enum: None, FocusLost, WorldChanged, ScreenChanged, Death, Escape, MenuHeld, Closed, Unloaded, Failed

## GameInputShareExtensions `1.0.0` — Input shares, as members of `GameInput`.
Extension members (C# 14): call them on the receiver (`GameInput.X`), not on `GameInputShareExtensions`.
- `GameInput.Share(GameInputShareOptions options) -> GameInputShare` — Takes what `options` names from the game until the share ends; Kiln gives it back at the latest when the window...
- `GameInput.Shares { get; } -> IReadOnlyList<GameInputShareInfo>` — Every live share, every mod's, oldest first; empty where there are none or Kiln cannot share input.

## GameInputShareInfo `1.0.0` — One live share as `GameInput.Shares` lists it: every mod's, oldest first.
- `GameInputShareInfo(string? ModId, string DisplayName, GameInputChannels Take, GameInputChannels Deciding, bool Suspended, GameInputFilter Filter, TimeSpan Age)`
- `Age { get; init; } -> TimeSpan` — Since it was taken.
- `Deciding { get; init; } -> GameInputChannels` — Of those, what it decides now: newer shares and an open game screen take the rest.
- `DisplayName { get; init; } -> string` — What it is for (`GameInputShareOptions.DisplayName`).
- `Filter { get; init; } -> GameInputFilter` — What it gives the game.
- `ModId { get; init; } -> string?` — The mod that took it, or null when Kiln does not know it.
- `Suspended { get; init; } -> bool` — A game screen is open, so its filters wait.
- `Take { get; init; } -> GameInputChannels` — The channels it takes.

## GameInputShareOptions `1.0.0` — What `GameInput.Share` takes and how it behaves.
- `DisplayName { get; init; } -> string?` — What the share is for, shown in `GameInput.Shares` and kiln.log; null or empty: the mod's id.
- `Filter { get; init; } -> GameInputFilter` — What the game gets instead, for the filtering channels.
- `OnEnd { get; init; } -> Action<GameInputShareEnd>?` — Once, when the share ends, with the reason, on the thread that saw the end (as the mod; not for...
- `Take { get; init; } -> GameInputChannels` — The channels taken from the game; at least one.
- `Update { get; init; } -> Func<GameInputFilter, GameInputFilter>?` — Asked for the values at each client step while the share lives, with the values it has; the answer replaces them.
- `Window { get; init; } -> UiWindow?` — A Kiln window the share belongs to: the share ends when the window closes, and the window closes when the share ends...

## GameLanguage — The game's text language (keen::LanguageId, from the game's reflection; docs/re/content.md 8.1).
- `static Current { get; } -> string` — "de-de", "en-us", ...; "en-us" when unknown (dedicated server, the game's source strings, an older build).
- `static KeyOf(uint languageId) -> string` — The key of a keen::LanguageId value.

## GameScreen — The game screen of the last UI frame.
- `GameScreen()`
- `GameScreen(GameUiState State, HudScreen Hud, ScreenKind Kind, uint StationWorkshop, CraftingScreen? Crafting, uint LanguageId, ulong Frame)`
- `CoversWorld { get; } -> bool` `0.2.35` — True when one of the game's menus covers the world, so the play HUD is not shown: the map, the inventory, a crafting...
- `Crafting { get; init; } -> CraftingScreen?` — The crafting menu that is open (or a production station's screen); null when none is.
- `Frame { get; init; } -> ulong` — Game UI frames since start, at the frame this was read.
- `Hud { get; init; } -> HudScreen` — The screen open in game: meaningful while `State` is `GameUiState.Play`, otherwise `HudScreen.Invalid`.
- `InGame { get; } -> bool` — True while a world is played: `GameScreen.State` is `GameUiState.Play`, whatever screen is open.
- `IsMainMenu { get; } -> bool` — True on the main menu (`ScreenKind.MainMenu`).
- `IsPaused { get; } -> bool` — True in the pause menu (`ScreenKind.PauseMenu`).
- `Kind { get; init; } -> ScreenKind` — A summary of `State` and `Hud`.
- `Language { get; } -> string` — The game's text language key ("de-de", ...).
- `LanguageId { get; init; } -> uint` — The game's `keen::LanguageId` of its text language; 0 when unknown.
- `static readonly None -> GameScreen` — No screen known: no UI state, no HUD screen, no crafting menu.
- `PopupOpen { get; init; } -> bool` `0.2.19` — One of the game's own popups is open over its UI: the item menu a right-click on an inventory slot opens (Equip...
- `State { get; init; } -> GameUiState` — The game's top-level UI state.
- `StationWorkshop { get; init; } -> uint` — The game's `keen::WorkshopId` of the crafting station the player uses; 0 when none.
- `Target { get; init; } -> EntityId` `0.2.12` — The entity the open screen is about, on the screens the game draws as a chest-style transfer screen: a storage...

## GameScreenRow `0.2.43` — A mod's row on one of the game's own screens (`GameScreenRows`).
- `GameScreenRow(HudScreen screen, UiText label)` — A row on `screen` with this label.
- `DisplayName { get; } -> string` — The label in the game's language now; never null.
- `Kind { get; } -> GameScreenRowKind` — `GameScreenRowKind.Action` with `GameScreenRow.OnPress`, else `GameScreenRowKind.Value`.
- `Label { get; } -> UiText` — The label: literal (not a localization key), one per game language if you like (`UiText.Of`).
- `Next { get; init; } -> Func<GameScreen, string?>?` — A value row's next value (what the value becomes, as the game shows on its upgrade page), drawn with the game's...
- `OnPress { get; init; } -> Action<GameScreen>?` — Makes the row an action row: called (on the game's UI thread, as your mod) after the UI frame in which the player...
- `Order { get; init; } -> int` — Your mod's rows on a screen are ordered by this (lower first, then in the order they were set).
- `Place { get; init; } -> GameScreenRowPlace` — Before or after the game's own rows of its kind.
- `Screen { get; } -> HudScreen` — The game's screen the row is on.
- `Tooltip { get; init; } -> UiText?` — A tooltip for the row: only on a screen whose own rows have one (`GameScreenRowSupport.Tooltips`; no screen's do...
- `Value { get; init; } -> Func<GameScreen, string?>?` — A value row's value, asked once a UI frame while the screen shows (on the game's UI thread, as your mod; keep it short).
- `When { get; init; } -> Func<GameScreen, bool>?` — Shows the row only while this answers true (asked once a UI frame while the screen shows, as your mod).

## GameScreenRowKind `0.2.43` — What a row on a game screen is (`GameScreenRow.Kind`).
enum: Value, Action

## GameScreenRowPlace `0.2.43` — Where a row goes on its screen, beside the game's own rows of its kind.
enum: After, Before

## GameScreenRowSupport `0.2.43` — What one of the game's screens takes on this game build (`GameScreenRows.Screens`).
- `ActionPlaces { get; } -> IReadOnlyList<GameScreenRowPlace>` — Where an action row may go.
- `ActionRows { get; } -> bool` — It takes action rows (`GameScreenRowKind.Action`).
- `Available { get; } -> bool` — Rows can show on it now (its capability row `GameScreenRowSupport.Capability` is on and kiln-core found its sites on...
- `Capability { get; } -> string` — The screen's capability row: `ui.screen_rows.` and the screen's name.
- `DisplayName { get; } -> string` — The screen's name; never null.
- `MaxRows { get; } -> int` — Rows of one kind the screen shows at most, every mod together (the first set first).
- `NextValues { get; } -> bool` — Its value rows can show a next value (`GameScreenRow.Next`).
- `Screen { get; } -> HudScreen` — The screen.
- `Tooltips { get; } -> bool` — Its rows carry a tooltip (`GameScreenRow.Tooltip`).
- `UnavailableReason { get; } -> string` — Why `GameScreenRowSupport.Available` is false, in plain words; empty when it is true.
- `ValuePlaces { get; } -> IReadOnlyList<GameScreenRowPlace>` — Where a value row may go.
- `ValueRows { get; } -> bool` — It takes value rows (`GameScreenRowKind.Value`).

## GameTextStyle `0.2.35` — Named game text appearances for `RenderDraw.GameText`.
enum: None, PlayerName, MapPlayerName, MapLabel, PlaceName, BossName, Title, Notice, Hint, UiScreenTitle `1.0.0`, UiWindowTitle `1.0.0`, UiSubsection `1.0.0`, UiListName `1.0.0`, UiBody `1.0.0`, UiControl `1.0.0`, UiSecondary `1.0.0`, UiCaption `1.0.0`, UiMark `1.0.0`, UiTab `1.0.0`, UiButton `1.0.0`, UiKeycap `1.0.0`, UiPlaceholder `1.0.0`

## GameTriggerChange `1.0.0` — A change of the game's requested trigger effect or of the player's setting, for `PadTriggers.OnGameEffect`.
- `GameTriggerChange(GameTriggerEffect Effect, bool Enabled)`
- `DisplayName { get; } -> string` — The change as text, for example "game trigger effect: BowFire".
- `Effect { get; init; } -> GameTriggerEffect` — The effect that the game requests from now on.
- `Enabled { get; init; } -> bool` — False: the player turned adaptive triggers off in the game's settings.
- `Gap { get; init; } -> bool` — True: changes before this one were lost, because more than 64 came since the last call.
- `Sequence { get; init; } -> ulong` — The number of this change.
- `TimeMs { get; init; } -> ulong` — When Kiln saw the change, in milliseconds since Windows started (GetTickCount64).

## GameTriggerEffect `1.0.0` — An adaptive trigger effect that the game requests (`PadTriggers.OnGameEffect`), with the game's own names.
enum: None, BowCharging, BowChargingComplete, BowFire, SpellCharging, SpellChargingComplete, SpellFire, SpellChannelling, SpecialAbilityIdle, SpecialAbilityCharging, SpecialAbilityFire, FishingIdle, FishingCharging, FishingCasting, FishingFishHooked, FishingReelIn

## GameUiState — keen::UiState: the game's top-level UI state.
enum: None, Preload, PreGame, Load, LoreIntro, LoreOutro, Credits, Play

## GameUserSettings `1.0.0` — What the player set in the game's own options: key and controller bindings and volumes, hosting or joined, without Kiln or the mod on the server.
- `static OnChanged(Action changed) -> IDisposable` — Calls `changed` on the game's main thread when a binding or a volume changes while the player is in a world (looked...
- `static TryGetBinding(GameAction action, out GameBinding binding) -> bool` — The keys and buttons `action` is bound to.
- `static TryGetVolumes(out GameVolumes volumes) -> bool` — The volumes of the game's sound options.

## GameVolumes `1.0.0` — The volumes of the game's sound options, each 0 to 1.
- `GameVolumes()`
- `GameVolumes(float Master, float Game, float Voice)`
- `Game { get; init; } -> float` — Game sounds.
- `Master { get; init; } -> float` — Master volume.
- `Voice { get; init; } -> float` — Voices.

## GemForgeCandidate `0.2.5` — One returned GEMS row.
- `GemForgeCandidate(uint Index, UiItemView SourceRow, UiItemView DisplayedGem, UiItemView? WeaponCarrier)`
- `DisplayedGem { get; init; } -> UiItemView` — The gem the row displays (for a socketed gem, the socket's gem).
- `Index { get; init; } -> uint` — The row's index in the list the game returned.
- `SourceRow { get; init; } -> UiItemView` — The row as the selection key sees it.
- `WeaponCarrier { get; init; } -> UiItemView?` — The weapon the gem is socketed in; null for a gem that is not socketed.

## GemForgeCandidatesResult `0.2.5` — Unavailable when the GEMS grid did not draw, changed during capture, expired, or could not be copied.
- `GemForgeCandidatesResult(bool Ok, string? Reason, GemForgeCandidatesSnapshot? Snapshot)`
- `Ok { get; init; } -> bool` — True when a list was captured.
- `Reason { get; init; } -> string?` — Why not; null when `GemForgeCandidatesResult.Ok`.
- `Snapshot { get; init; } -> GemForgeCandidatesSnapshot?` — The captured list; null when not `GemForgeCandidatesResult.Ok`.

## GemForgeCandidatesSnapshot `0.2.5` — The game's returned GEMS list for the local player's inventories, including offscreen rows.
- `GemForgeCandidatesSnapshot(ulong Session, ulong Frame, ulong CaptureMs, ulong Generation, EntityId LocalPlayer, byte Mode, SlotId? SelectedRow, UiItemView? SelectedWeapon, IReadOnlyList<GemForgeCandidate> Candidates)`
- `Candidates { get; init; } -> IReadOnlyList<GemForgeCandidate>` — The rows of the GEMS list, including offscreen ones.
- `CaptureMs { get; init; } -> ulong` — When it was captured, on the `Environment.TickCount64` clock.
- `Frame { get; init; } -> ulong` — The game UI frame of the capture.
- `Generation { get; init; } -> ulong` — Changes when the list or its context changes.
- `LocalPlayer { get; init; } -> EntityId` — The local player's entity.
- `Mode { get; init; } -> byte` — The game's mode byte (0 to 4).
- `SelectedRow { get; init; } -> SlotId?` — The slot of the selected row; null when none is selected.
- `SelectedWeapon { get; init; } -> UiItemView?` — The selected weapon; null when none is selected.
- `Session { get; init; } -> ulong` — The client session of the capture.

## GpuFrameClock `0.2.45` — The game's GPU frame clock (`Render.GpuFrames`): the frame counters on the game's own graphics device, read as they are.
- `GpuFrameClock()`
- `GpuFrameClock(bool Available, long Next, long Submitted, long Completed, int FramesInFlight, string Detail)`
- `Available { get; init; } -> bool` — The numbers are the game's own.
- `Completed { get; init; } -> long` — Every frame up to and including this one has finished on the GPU.
- `Detail { get; init; } -> string` — Why the clock is not available, in words; empty when it is.
- `FramesInFlight { get; init; } -> int` — How many frames the GPU may work on at once (2 on the game builds measured).
- `IsFinished(long frame) -> bool` — The GPU finished every command of `frame` (a `GpuFrameClock.Next` you stamped an image with): true once...
- `Next { get; init; } -> long` — The frame the game's renderer builds now: stamp each use of an image with it (only while `Available`: it is 0...
- `Submitted { get; init; } -> long` — The last frame the game handed to the GPU.

## Hud — HUD lines, self-drawn panels, layout editing and short pop-up messages.
- `static Available { get; } -> bool` `0.2.57` — Whether this client can arrange panels.
- `static BeginArrangement() -> HudArrangement?` `0.2.57` — Start an exclusive layout preview as the calling mod.
- `static Find(string id) -> HudLine?` `0.2.71` — The line `Hud.Show` made with `id`, or null when there is none (never shown, or removed).
- `static IsArranging { get; } -> bool` `0.2.57` — Whether an editor currently has the exclusive arrangement lease.
- `static MouseActive { get; } -> bool` `1.0.0` — True while the player has freed the mouse for the open `UiWindowOptions.HudMouse` panels, including in toggle mode.
- `static MouseChanged -> Action<bool>?` `1.0.0` — True when the shared HUD key frees the mouse, false when the game gets it back.
- `static MousePanels { get; } -> IReadOnlyList<HudMousePanel>` `1.0.0` — All open panels that use the shared HUD key, even between presses, in registration order.
- `static Panel(string id, HudPanelOptions options) -> HudPanel` `0.2.57` — Register a self-drawn HUD panel from live mod code.
- `static Panels { get; } -> IReadOnlyList<HudPanelSnapshot>` `0.2.57` — Detached snapshots of registered panels and measured shared HUD-line boxes, including hidden ones.
- `static Remove(HudLine line) -> void` — Removes `line` from the screen.
- `static Remove(string id) -> void` — Removes the line with `id`, if there is one and it is your mod's (shown by your mod's `Hud.Show`).
- `static Show(string id, Func<string> text, HudAnchor anchor = HudAnchor.TopLeft, Color? color = null) -> HudLine` — A line whose text is computed every frame (render thread).
- `static Show(string id, string text = "", HudAnchor anchor = HudAnchor.TopLeft, Color? color = null) -> HudLine` — Shows (or returns the existing) line `id` at `anchor`.
- `static Toast(string text, ToastKind kind = ToastKind.Info, double seconds = 4) -> void` — A message in the corner of the screen for `seconds` (any thread).

## HudAnchor — Where HUD text sits.
enum: TopLeft, TopCenter, TopRight, MiddleLeft, Center, MiddleRight, BottomLeft, BottomCenter, BottomRight

## HudArrangement `0.2.57` — One mod's exclusive layout preview.
- `Apply() -> bool` — Commit pending changes to the active profile and end the lease.
- `Cancel() -> bool` — Discard pending edits and end the lease.
- `Dispose() -> void` — Cancel an unfinished lease.
- `IsActive { get; } -> bool` — Whether the lease is still active.
- `MoveTo(HudPanelSnapshot panel, float x, float y) -> bool` — Move the top left to display pixels, keeping the current anchor.
- `Reset(HudPanelSnapshot panel) -> bool` — Preview the owner's defaults for one panel.
- `ResetAll() -> bool` — Preview defaults for all currently registered panels and line boxes.
- `Resize(HudPanelSnapshot panel, float scale) -> bool` — Set an absolute uniform multiplier.
- `SetHidden(HudPanelSnapshot panel, bool hidden) -> bool` — Change whether this panel is hidden in ordinary play.
- `SetLayout(HudPanelSnapshot panel, HudPanelLayout layout) -> bool` — Set the whole layout.

## HudLine — A HUD line created by `Hud.Show`.
- `Anchor { get; set; } -> HudAnchor` — Where on the screen the line sits.
- `Color { get; set; } -> Color` — The text colour.
- `Dispose() -> void` — Removes the line from the screen (`Hud.Remove`).
- `Icon { get; set; } -> UiImage?` `1.0.0` — A picture before the text (`Ui.LoadImage`, `Ui.ItemImage`), drawn as it is, 23 units square, in the game's look (the...
- `Id { get; } -> string` — The line's id, as given to `Hud.Show`.
- `PlayHudOnly { get; set; } -> bool` `0.2.35` — Shown only on the game's play HUD: the line is left out while one of the game's menus covers the world...
- `Provider { get; set; } -> Func<string>?` — When set, called every frame for the text instead of `HudLine.Text` (render thread).
- `Text { get; set; } -> string` — Text shown (any thread).
- `Value { get; set; } -> string?` `1.0.0` — A value drawn bold after the text and a dot ("Cinderwatch .

## HudMousePanel `1.0.0` — An open window that takes part in the shared HUD key.
- `HudMousePanel(string ModId, string DisplayName)`
- `DisplayName { get; init; } -> string` — The window's visible title, or "Window" if it has none.
- `ModId { get; init; } -> string` — The mod that opened it.

## HudPanel `0.2.57` — A panel the registering mod draws itself.
- `Available { get; } -> bool` — False for an inert, removed or retired handle.
- `Dispose() -> void` — Unregister this handle.
- `Id { get; } -> string` — The local registration id.
- `IsArranging { get; } -> bool` — An editor is arranging panels.
- `IsVisible { get; } -> bool` — Draw the ordinary panel only when true.
- `OccupiedRect { get; set; } -> UiRect?` `1.0.0` — Optional live occupied rectangle in display pixels for a collapsible or animating panel that currently occupies a...
- `Placement { get; } -> UiPlacement?` — Last measured placement in window units, or null before measurement or after removal.
- `Rect { get; } -> UiRect` — The measured rectangle in display pixels, also available to a preview.
- `Reset() -> void` — Restore this panel's defaults in the active profile and discard its pending edit.
- `Scale { get; } -> float` — Effective display pixels per authored unit including user scaling and fitting.
- `Visible { get; set; } -> bool` — Whether the owner has content to show.

## HudPanelLayout `0.2.57` — A player's layout for one panel in the active profile, before fitting to the current display.
- `HudPanelLayout()`
- `HudPanelLayout(HudAnchor Anchor, float OffsetX, float OffsetY, float Scale = 1, bool Hidden = false)`
- `Anchor { get; init; } -> HudAnchor` — Viewport anchor for this panel.
- `Deconstruct(out HudAnchor Anchor, out float OffsetX, out float OffsetY, out float Scale, out bool Hidden) -> void`
- `Equals(HudPanelLayout other) -> bool`
- `Hidden { get; init; } -> bool` — Hide this panel during ordinary play.
- `OffsetX { get; init; } -> float` — Signed horizontal offset from the anchor, in the panel's units.
- `OffsetY { get; init; } -> float` — Signed vertical offset from the anchor, in the panel's units.
- `static operator !=(HudPanelLayout left, HudPanelLayout right) -> bool`
- `static operator ==(HudPanelLayout left, HudPanelLayout right) -> bool`
- `Scale { get; init; } -> float` — Uniform multiplier on the panel dimensions.
