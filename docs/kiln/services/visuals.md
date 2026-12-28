# kiln.visuals / Kiln.Visuals: equipment and glider visual overrides

Since 0.2.0-dev.32.30, `Kiln.Visuals` (`<KilnServices>Visuals</KilnServices>`) lets server and client mods override the visual appearance of an entity's five armour slots (`Head`, `UpperBody`, `Arms`, `LowerBody`, `Feet`), `Shield`, `MainHand`, and `Glider` without altering real equipped items, armour ratings, perks, gems, damage, hitboxes, durability, or glider flight physics. Since 0.2.0-dev.32.35 they can also give a slot or an item its own three tint colours ([Colours](#colours-since-020-dev3235)). Since 0.2.0-dev.33.17 five body slots tint a character's skin, eyebrows and eyes and change or colour its hair and beard ([Body slots](#body-slots-since-020-dev3317-experimental-kilnx037)); the character's saved look is [Appearance](appearance.md). For models on animated creature joints, see [creature visuals](../modding/creature-attachments.md).

| Part | Where | What |
|---|---|---|
| `kiln.visuals` v2 | `native/core/abi/services/kiln_visuals.h`, `native/services/visuals/` (`kiln-visuals.dll`) | Lock-free RCU snapshot store, `ResolveEquipmentVisuals` detour (armour/shield/main-hand substitution, dye control, tint colours through Kiln-owned dye copies, mask recomputation, shield/main-hand hide via `hideMask` bits), `kiln_visuals_entities` server ECS program (replicated held weapon/shield visual entities for villagers and NPCs without `Equipment` + `PlayerState`), `ResolveSpawnEntityRequest` mid-hook (glider `placedEntity` substitution), owner-revocation cleanup. v2 (0.2.0-dev.32.35) appends `set_ex`, `set_batch_ex` and `get_effective_ex` (colours), `KILN_VISUAL_KEEP` and the `COLORS` and `BASE_LAYER` flags to the v1 table |
| `Kiln.Visuals` | `managed/services/Kiln.Visuals/` | `VisualSlot`, `VisualOverrideFlags`, `VisualOverride`, `VisualColors`, `Visuals` static API, server priority resolution, `EffectiveChanged`, client local preview tracking, per-item colours, and internal `kiln:visuals` (v1) and `kiln:visuals2` (with colours) replication |
| `Kiln.TestKit` | `managed/Kiln.TestKit/Fakes/Visuals/` | Recording fake of `kiln.visuals` v2 (`KilnHarness.Visuals`, colours included) for offline `dotnet test` mod suites |
| Lab test mod | `mods/tests/visuals-test/` (with companion `Peer/`) | Dedicated/hosted lab verification for weapons, shields, shield hide stance preservation, gliders, two-mod priority, and cleanup |

## Timed creature attachments

Use [CreatureAttachments.ListForHiding and CreatureAttachment.Hide](prop-geometry-and-attachments.md#timed-visibility) for an independent model already attached to a creature. The request belongs to the calling mod and expires automatically. Each supporting Kiln client suppresses that child's model at draw time. The creature keeps its existing equipment and behavior.

## Server-authoritative overrides

Server-side calls run on the server tick thread (`[ServerOnly, TickThreadOnly]`), update the native `kiln.visuals` table immediately, and automatically replicate winning overrides to all ready Kiln clients over the internal `kiln:visuals` v1 channel (`required: false`).

```csharp
if (Visuals.Available)
{
    Visuals.Set(player, [
        VisualOverride.Show(VisualSlot.Head, helmItem, dye: dyeItem),
        VisualOverride.Hide(VisualSlot.Shield),
        VisualOverride.Show(VisualSlot.MainHand, swordItem, priority: 10),
    ]);

    if (Visuals.GliderAvailable)
        Visuals.Set(player, VisualOverride.Show(VisualSlot.Glider, gliderItem));

    var headLook = Visuals.Effective(player, VisualSlot.Head);
    Visuals.Clear(player, VisualSlot.MainHand);
    Visuals.ClearAll(player);
}
```

- **Priority layering**: Multiple mods may override the same `(entity, slot)`. Higher `VisualOverride.Priority` wins; equal priorities break deterministically by native owner id. Calling `Visuals.Clear(entity, slot)` or `Visuals.ClearAll(entity)` clears only the calling mod's entries and falls back to the next highest-priority mod.
- **Change notifications**: `Visuals.EffectiveChanged` fires on the server tick thread only when the winning server-authoritative override for `(entity, slot)` actually changes (including on `Set`, `Clear`, `ClearAll`, player departure, entity despawn, and mod unload). Lower-priority edits hidden behind a higher-priority winner fire no event and send no network delta.
- **Vanilla client compatibility**: `MainHand`, `Shield`, and `Glider` spawn server-replicated entities, so both vanilla and Kiln clients see swapped weapons, swapped or hidden shields, and swapped gliders. Armour overrides render on Kiln clients via `kiln:visuals` v1 while vanilla clients continue to see the real equipped or native vanity armour cleanly.
- **Shield hide and animation stance**: Hiding `VisualSlot.Shield` sets the shield hide bit in `VisualEquipmentMask` without clearing `resolved[Shield].itemInfo`, preserving `SingleAndShield` idle and block stances.

## What a player is seen in (since 1.0)

`Visuals.Seen(player, slot)` answers what a player is seen in right now: the item, the entity that is drawn, and where to play an
effect on it. `SeenGearChangedEvent` tells when it changes. A mod's look counts before the vanity piece, and the vanity piece
before the armour. It works on a server for every player and on a client for the own player and those it has near. An open wing is
an entity of its own with five slots; a weapon and a shield have none, so `AttachTo` names the player and the part of the body
they hang on. `Empty` (nothing is there) and `Unknown` (it can't be read now) are two answers. Nothing is watched while no mod
listens. `SeenGear.Is("Armor_T0_Fur_Chest")` says whether it is a certain piece, by name or id, on a server and a client alike;
`DisplayName` (never empty) and `Name` (the internal one) say what it is called. The page [effects on what a player wears](../modding/worn-effects.md) has the slots, the wing and an example.

## Villagers and NPCs

Villagers and other NPCs do not carry the player-only `Equipment` + `PlayerState` components that the game's `equipment_visuals` system queries, so `kiln.visuals` registers a server-only ECS program (`kiln_visuals_entities`) to manage their held `visualEntity` attachments directly:

```csharp
if (Visuals.Available)
{
    Visuals.Set(villager.Entity, [
        VisualOverride.Show(VisualSlot.MainHand, dragonSword, flags: VisualOverrideFlags.ApplyWhenEmpty),
        VisualOverride.Show(VisualSlot.Shield, buckler, flags: VisualOverrideFlags.ApplyWhenEmpty),
    ]);
}
```

- **Pass `ApplyWhenEmpty`**: Villagers normally have empty weapon and shield slots (crafters lack `SlotSelection` altogether). Without `VisualOverrideFlags.ApplyWhenEmpty`, an override on an empty slot is ignored just as it is on players.
- **What renders**: Any equipment item with a non-zero `visualEntity` template (`MainHand` weapons including dual daggers, `Shield` items, and rigid headgear attachments) spawns as a server-replicated child entity attached with `DespawnLink` and `PlayerInRange` to the NPC's `AnimationGraphSlotComponent` bones (`HandR`, `HandL`, `ArmL`, `Head`). Skinned armour slots (`Head`..`Feet` `visualModel`) continue to render via `ResolveEquipmentVisuals` on Kiln clients for townsfolk/assistants that carry `RenderEquipment`.
- **Vanilla client and savegame safety**: Spawned held visual entities replicate through the game's standard `CreateEntity` / `SlotAttachment` pipeline, so vanilla and Kiln clients both see them without template edits. Items with `EquipmentSlotType::Invalid` (non-equipment world props) are rejected, and all valid equipment `visualEntity` templates carry `DoNotSave`, leaving saves and villager AI untouched.
- **Automatic cleanup**: Calling `Visuals.Clear` / `Visuals.ClearAll`, setting `VisualOverride.Hide`, hiding the holder (`Hide.isHidden`), unloading the mod, or despawning the villager destroys the spawned visual entity cleanly.

## Client local try-on preview

Client mods (such as wardrobe or barber UIs) can preview looks locally on the local player before committing changes to the server:

```csharp
if (Visuals.Available)
{
    Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.UpperBody, chestItem, flags: VisualOverrideFlags.ApplyWhenEmpty));
    Visuals.ClearLocalPreview(VisualSlot.UpperBody);
    Visuals.ClearAllLocalPreview();
}
```

- Local preview overrides carry `KILN_VISUAL_FLAG_LOCAL_PREVIEW` and always win locally over synced server overrides on this client, regardless of priority.
- Local preview entries are never sent to the server and never visible to remote players.
- Local preview entries are cleared automatically when the mod unloads, when disconnecting from the server, or when changing client worlds.
- Because `local_player_ui_render_setup` calls `ResolveEquipmentVisuals`, `UiCharacterPreview` automatically reflects both synced armour overrides and local try-on previews. Tint colours reach it too when `visuals.colors_preview` is on (since the next release; [Colours](#what-is-not-coloured)); off, the preview shows the slot's dye.
- A try-on can carry colours: `Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.UpperBody, colors))` (needs `Visuals.ColorsAvailable`).

## Colours (since 0.2.0-dev.32.35)

A material can have up to three dye channels. A slot or an item can have its own three colours.
`VisualColors` holds them (`Color0`, `Color1`, `Color2`, each a `Kiln.Color`). Use `VisualColors.All(color)`
to give one colour to all three.

```csharp
var teal = new VisualColors(new Color(16, 128, 144), new Color(32, 48, 64), new Color(230, 220, 200));

if (Visuals.Available && Visuals.ColorsAvailable)
{
    // per slot, by a mod, with priority like any override: keep the worn piece, change its colours
    Visuals.Set(player, VisualOverride.Recolor(VisualSlot.UpperBody, teal, priority: 5));
    // or swap the piece and colour it in one override
    Visuals.Set(player, VisualOverride.Show(VisualSlot.Head, hoodItem) with { Colors = teal });
}

// per item: the colours stay with this cloak, whoever wears it
if (Visuals.ColorsAvailable && Capabilities.Is("saves.instance_data") && Capabilities.Is("items.instances"))
{
    var cloak = Items.Equipped(player, EquipmentSlot.ArmourUpperBody);
    if (!cloak.IsNone)
    {
        Visuals.SetItemColors(cloak, teal);
        VisualColors? kept = Visuals.ItemColors(cloak);   // teal
        Visuals.ClearItemColors(cloak);                   // back to the cloak's dye
    }
}
```

### Weapons, shields and dye channels (since 1.0)

`Visuals.ItemDyeChannels(itemId)` reads the item’s visual model, then its equipment entity model
or icon model if the earlier reference is empty. It counts the distinct channels in both layers
of all its Pbr materials. A model with no masks returns `0`. Missing model or material data
returns `null`. Dedicated servers have no stock rendering resources.

| Item | What the current game models support |
|---|---|
| Weapons, shields and tools | No dye channels. Use one tint over the whole model. |
| Armour | Many pieces have three channels. Some have none. Read the count on a client or host. |
| A mod’s own model | The masks on its material decide which of channels 0, 1 and 2 work. |

On the server tick, give one stack of a weapon a copper tint. Alpha sets the strength.
Zero leaves the original colour alone, 255 applies the full multiplier. Multiplication can
darken or colour the original texture. It cannot brighten it.

```csharp
static void Copper(EntityId player, bool enabled)
{
    if (!Capabilities.Is("items.instances") || !Capabilities.Is("saves.instance_data")) return;
    var item = Items.Held(player);
    if (item.IsNone) return;
    if (enabled) Visuals.SetItemTint(item, new Color(245, 135, 80, 180));
    else Visuals.ClearItemTint(item);
    Color? saved = Visuals.ItemTint(item);
}
```

For a shield, take `Items.Equipped(player, EquipmentSlot.Shield)`. Use the same item reference
to clear a tint after moving the item. The lookup returns the saved colour, including its strength.
A new colour replaces the previous one. Clearing the multiplier leaves the dyes in place.

- `Visuals.SetItemDye(item, channel, color)` changes one channel on a host. Other channels keep
  their stored colours or start white. `ItemDyeResult.NoChannel` leaves the item alone, including
  when a mask skips a channel. `ModelUnavailable` means Kiln could not read the model here.
  With a known palette on a dedicated server, use `SetItemColors` to send all three.
  Read the palette with `ItemColors` and remove it with `ClearItemColors`.
- The new tint and single-channel calls remember the setting mod. Its colours stop drawing
  when it unloads and return when it loads again. The existing `SetItemColors` stores a palette
  independent of the mod. All three calls use the same per-world item data.
- For a held or sheathed item, the server matches the stack and item type to the separate
  model entity in the player’s equipment. Each 1.0 client applies the colours to that instance.
  Identical swords on other players keep their own colours. A higher-priority model colour
  overrides the item until it clears. The optional `kiln:held_tints` channel needs 1.0 on both
  ends. A 33.x peer keeps its existing slot colours and sees no new held-item multiplier.
- The inventory character preview uses the three dye colours on slots with a model and
  masks. It has no whole-model multiplier for a plain weapon. The per-instance path covers
  the model entity listed in equipment, excluding separate children of paired weapons,
  ground pickups and inventory icons. A saved tint returns when that stack is equipped again.
  The in-game appearance of held masks and sheathed models still needs a client check.

### Per slot and per item

| | Per slot (`VisualOverride.Colors`, `VisualOverride.Recolor`) | Per item (`Visuals.SetItemColors`) |
|---|---|---|
| Belongs to | the mod that set it, on one entity's slot | the item |
| Lasts | until the mod clears it, the entity leaves or despawns, or the mod unloads (like every override) | until `ClearItemColors` or the item is destroyed; through moves between players and chests, saves and restarts |
| Slots | `Head`..`Feet`, `Shield`, `MainHand` (not `Glider`: no colours) | the item's slot while it is the piece drawn there: the vanity piece, else the armour piece; the shield; the held item |
| Entities | players, and villagers and NPCs whose armour the game draws (`RenderEquipment`) | players |
| Where | server (`Set`), or one client (`SetLocalPreview`) | server (the host when hosting) |

- `Recolor` keeps the piece the player wears in that slot (vanity over armour, as the game draws it) and changes only its
  colours (native `KILN_VISUAL_KEEP` with `KILN_VISUAL_FLAG_COLORS`). It is an override like the others: when it wins, the
  worn piece shows, not a lower override's swap. It can carry a dye too (`with { Dye = dye }`).
  `Show(...) with { Colors = ... }` swaps the piece and colours it.
- `Colors` on a `Hide` or on the `Glider` slot throws `ArgumentException`. Colours need `Visuals.ColorsAvailable`
  (`visuals.colors`); without it `Set` and `SetLocalPreview` throw `KilnUnavailableException` for an entry with colours,
  and overrides without colours work as before.
- `Visuals.Effective(entity, slot)` returns the winning override with its `Colors` (null when it has none).
- Per-item colours are Kiln's own instance data: owner `kiln:visuals`, key `colors` (the dye colours and optional tint as `Color.Rgba`),
  in the same bundles as every mod's item data (`instances/kiln:visuals`, `character-instances/<character>/kiln:visuals`),
  kept, matched, parked and dropped by the [instance data](saves.md) rules. InstanceData's events never name it (as
  the Gate's `kiln:gate`: a Kiln owner, not a mod's data); `/instances` lists it.
- On the server tick Kiln finds what each player's slots draw and gives the slots whose item has colours an entry of its
  own (owner `kiln.visuals.items`): right after a change, and every 30 steps for equipment changes, joins and loads. A
  player who swaps a coloured piece in sees its colours within about a second.

### Precedence

From the top:

1. A local try-on on that client (`SetLocalPreview`). It never selects the shared wing, even on a host.
2. A mod's `Set` override (`Show`, `Hide`, `Recolor`), by priority, then owner id.
3. An extra equipment slot linked with [`SetSlotLook`](#show-an-extra-slots-item-since-10) since 1.0.
4. The worn item's colours (`SetItemColors`).
5. The game's worn piece with its dye.

Clearing a layer shows the next. Kiln's entries for extra slots and item colours use the native base layer
(`KILN_VISUAL_FLAG_BASE_LAYER`), which every entry without it beats.

### Kiln clients only

- Colours draw on Kiln clients with this kiln.visuals (`visuals.colors` on). Players without Kiln, and Kiln clients from
  before 0.2.0-dev.32.35, see the worn piece in its dye: the server sends colours on `kiln:visuals2` only, and gives
  older Kiln clients (`kiln:visuals` only) the same overrides without them (a `Recolor` entry is left out, a swap with
  colours arrives as the plain swap).
- Nothing about the item changes in the game: the colours are not saved in the game's world or character file, not seen
  by the game's own sync, and gone with the mod or Kiln. Per-item colours come back whenever Kiln runs with the saves.

### What is not coloured

- **Trim without a tint mask stays unchanged.** The colours replace the three tint colours of the piece's colour
  combination, so only the parts of its texture that take tint colours change. Gold trim or metal that the artists did
  not put in a tint channel keeps its own colour, whatever the colours are; which parts take which colour depends on the
  piece.
- **The game's previews show the colours when `visuals.colors_preview` is on**. The equipment
  screen's character and `UiCharacterPreview` look the slot's dye up again by its id, so a dye copy never reaches them
  (docs/re/building.md 3.2.1); kiln.visuals puts the same colours into the preview's own appearance records instead
  (3.2.2), under the same precedence (try-on, mod override, item colours, dye). Where that capability is off (an unmeasured
  game build, the equipment hook not active) they show the dye, as before. The character in the world is coloured, try-ons
  included.
- Gliders have no colours.
- The game spawns separate weapon and shield entities without reading the slot’s dye
  (docs/re/building.md 3.2.1). Use the per-item calls above for players. The separate
  weapons that Kiln spawns for villagers do not take those colours.

### How it works (native)

`ResolveEquipmentVisuals` fills each slot with its item, its dye id and a pointer to the dye's `ItemInfo`. The renderer
reads that dye pointer for the slot's three colours only, within the frame (docs/re/building.md 3.2.1). For a slot with
colours kiln.visuals hands it a Kiln-owned copy of the dye's `ItemInfo` (of the item's own when it has no dye) with the
colours and `isSet` written at the offsets the game's type data gives (`ItemInfo.itemColorCombinationSetup`). The dye id
stays, so everything that looks the dye up by id still finds the real dye. Copies are shared by every slot with the same
colours, freed 5 seconds after their last use, and at most 4096 live at once; past that a slot keeps its dye's colours
until copies free up, and kiln.log says so once (a warning with the number of colour sets refused, repeated at most once a
minute while it goes on): a recolour that shows the dye with that line in the log hit the limit. With the colour fields missing from the type data `visuals.colors` is off and colour entries
draw as their plain override. The preview is a second place the colours go (`visuals.colors_preview`): an AFTER subscription on
the gameFunctions entry `preview.appearancePrefix` that, after the game wrote the preview's 24 appearance records, writes the colours the same thread's resolve drew into the records of
those slots (docs/re/building.md 3.2.2); nothing else of the record changes.

### Example: a window with three pickers recolouring the chest piece

A client window with three [colour pickers](../ui.md#a-colour-picker-since-020-dev3235): the player sees the colours
on their own character while dragging (a try-on), and "Keep" asks the mod's server side to keep them on the chest piece.
The mod decides who may do it and what it costs; Kiln does not.

```csharp
public sealed record KeepChestColors(uint C0, uint C1, uint C2) : INetMessage<KeepChestColors>
{
    public void Encode(NetWriter w) => w.UInt32(C0).UInt32(C1).UInt32(C2);
    public static KeepChestColors Decode(ref NetReader r) => new(r.UInt32(), r.UInt32(), r.UInt32());
}

public sealed class Wardrobe : Mod
{
    private NetChannel _net = null!;
    private Color _c0 = new(176, 32, 32), _c1 = new(40, 40, 40), _c2 = new(212, 175, 55);

    public override void OnLoad()
    {
        _net = Network.Channel("wardrobe:main", "1").Register<KeepChestColors>((m, ctx) =>
        {
            // server, tick thread: the mod's own rules go here
            if (!Visuals.ColorsAvailable || !Capabilities.Is("items.instances") || !Capabilities.Is("saves.instance_data")) return;
            var chest = Items.Equipped(ctx.Player, EquipmentSlot.ArmourUpperBody);
            if (!chest.IsNone)
                Visuals.SetItemColors(chest, new VisualColors(Color.FromRgba(m.C0), Color.FromRgba(m.C1), Color.FromRgba(m.C2)));
        }, NetDirection.ToServer);

        Ui.Window("Chest colours", ui =>
        {
            if (!Visuals.Available || !Visuals.ColorsAvailable)
            {
                ui.TextDisabled("Colours need Kiln 0.2.0-dev.32.35 or later");
                return;
            }
            var changed = false;
            ui.Text("Main");   changed |= ui.ColorPicker("c0", ref _c0, size: 140 * ui.Scale);
            ui.Text("Second"); changed |= ui.ColorPicker("c1", ref _c1, size: 140 * ui.Scale);
            ui.Text("Trim");   changed |= ui.ColorPicker("c2", ref _c2, size: 140 * ui.Scale);
            if (changed) Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.UpperBody, new VisualColors(_c0, _c1, _c2)));
            if (ui.Button("Keep")) _net.SendToServer(new KeepChestColors(_c0.Rgba, _c1.Rgba, _c2.Rgba));
            ui.SameLine();
            if (ui.Button("Back")) Visuals.ClearLocalPreview(VisualSlot.UpperBody);
        }, new UiWindowOptions { Width = 360, Height = 640, StartOpen = false });
    }
}
```

The try-on shows only on this client; once the server keeps the colours, every Kiln client sees them, and they stay
with the chest piece through trades and restarts. (The third picker is named "Trim": on pieces whose trim takes a tint
colour. See [What is not coloured](#what-is-not-coloured).)

### No policy

Kiln gives the mechanism only: no cost, no limit on how many items or players have colours, no allowed palette, and no
rule about who may colour what. A mod that wants a dye cost, an unlock or a palette builds it on top.

## Body slots (since 0.2.0-dev.33.17, experimental KILNX037)

Eighteen slots for the character's own body (its colours, hair and beard, and 13 more body parts), beside the equipment
slots. They layer like the rest (priority, per-mod clear,
`Effective`, `EffectiveChanged`) and change what Kiln clients draw, not the character's saved look: that is
[Appearance](appearance.md).

| Slot | Takes | Needs |
|---|---|---|
| `VisualSlot.Skin`, `EyeBrows`, `Eyes` | `VisualOverride.Recolor` with the colour in `Color0` (no item, hiding, dye or flags) | `visuals.colors` on the server; `visuals.body_colors` to draw on a client |
| `VisualSlot.Hair`, `Beard` | `VisualOverride.Show` with a hairstyle or beard item (a `LookItemRef` of `CharacterCatalog`, or a mod hair block's item), `Hide` for none | `visuals.body` |
| `VisualSlot.Hair`, `Beard` | `Recolor` with any colour in `Color0`, or `VisualOverride.HairColor(slot, colour)` with one of the game's hair colours | `visuals.colors` on the server; `visuals.hair_colors` to draw on a client |
| `VisualSlot.BodyHead`, `BodyEyeBrow`, `BodyNeck`, `BodyCollar`, `BodyChest`, `BodyWaist`, `BodyCrotch`, `BodyUpperArms`, `BodyLowerArms`, `BodyHands`, `BodyUpperLegs`, `BodyLowerLegs`, `BodyFeet` | `VisualOverride.Show` (pass `VisualOverrideFlags.ApplyWhenEmpty` to add a part into an empty slot such as `BodyEyeBrow`), `Hide` to suppress the preset's part, or `Clear` (no colours, dye or `PreserveAnimationSets`) | `visuals.body_parts` (`Visuals.BodyPartsAvailable`) |

```csharp
if (Visuals.Available && Visuals.ColorsAvailable)
{
    Visuals.Set(player, VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(new Color(60, 125, 217))));
    Visuals.Set(player, VisualOverride.HairColor(VisualSlot.Hair, CharacterCatalog.HairColors[3].Id));
}
if (Visuals.Available && Visuals.BodyAvailable)
    Visuals.Set(player, VisualOverride.Hide(VisualSlot.Beard));
```

- **Skin, eyebrows, eyes**: the game draws every body part with the character's three colours; Kiln puts the winning
  entry's colour in their place, so every part takes it. There is one skin colour per character, not one per part.
- **Hair and beard colours**: the game draws hair through a colour gradient texture, one per hair colour preset. A free
  colour is drawn with the gradient of the game's hair colour nearest to it (`CharacterCatalog.Nearest`, swatch distance);
  `VisualOverride.GradientColor` names the preset outright. A colour no preset is close to comes out as the nearest one:
  Kiln makes no gradient textures of its own for exact colours.
- **Hair and beard layer their style and their colour apart.** The style (a `Show` item or `Hide`) goes to the best entry
  that has one, the colour to the best entry with colours that doesn't hide, so one mod's recolour (or a try-on colour)
  colours another mod's hairstyle instead of putting the character's own back. A style entry with colours of its own
  wins both; a hidden slot has no colour. `Effective` reports the result.
- **Kiln's look overlay** draws a character's mod hairstyle, mod beard, or custom body parts (`CharacterLook.Parts`,
  [Appearance](appearance.md)) as base-layer entries of Kiln's own (with `ApplyWhenEmpty` so empty slots such as
  `BodyEyeBrow` or a bald head draw too): any mod's `Visuals.Set` or `SetLocalPreview` override wins over it, and any
  mod's hair/beard recolour colours it.
- **Armour hiding rules match the game.** Body-part overrides apply inside `ResolveEquipmentVisuals` before the 24-slot
  `hideMask` and `blendShapeMask` recomputation loop, so wearing a chestpiece, helmet, gloves or boots hides underlying
  custom body parts just as it hides vanilla body parts, and a custom body part's own `Hides` / `Fits` flags participate
  in mask computation as well.
- **Previews**: the equipment screen's paper doll and `Ui.CreateCharacterPreview` show the local player's skin, eyebrow
  and eye colours too (with `visuals.colors_preview` and `visuals.body_colors`; char-1b-body): the AppearancePrefix hook
  that writes item colours into the preview's records also writes the body records the game gave the character's colours
  (records 0..`body/slot.body_last`), each colour the entity sets and no other. Each preview keeps its own copy. A hair
  colour's gradient is not shown there yet (the preview binds it in `preview/Update`), and the creator's and the
  character select screen's previews (other `AppearancePrefix` callers with no resolve) show the saved look. Body-part
  slots show on the barber's, the creator's and the player's own figure since 0.2.0-dev.33.42 (`visuals.preview_parts`,
  [character-editor.md](character-editor.md#body-parts-in-the-preview-since-020-dev3342)); a local `SetLocalPreview` on them rides
  `ResolveEquipmentVisuals` and shows in the world and on the player's own pages.
- **Players without Kiln** see the character's saved look.

How it works: `visuals.bodyEquipmentWorker` (the client job that draws a character's body) has two Kiln taps. `bodyColors`
(after the worker's three colour lookups) writes the winning skin, eyebrow and eye colours into its frame;
`hairGradient` (after `visuals.gradientLookup` for the hair or beard slot) returns the gradient texture of the colour
preset the winning entry names. Hairstyle, beard, and the 13 humanoid body-part items go through the equipment hook
(`ResolveEquipmentVisuals`) as armour does. RE:
[character-editor-body.md](../../re/character-editor-body.md) section 2.

## Body shapes (since 0.2.0-dev.33.18, experimental KILNX037)

A character's size ([Appearance, body shape](appearance.md#body-shape)): mods set it with `CharacterBody.Set` or
`Appearance.Set` on the server; this section is how it is drawn.

- **Sync**: the server sends each entity's shape to Kiln clients on `Network.Channel("kiln:bodies", "1", required: false)`:
  a snapshot when a client becomes ready (chunked to the channel's limit), then a `Set` or `Clear` per change. Frames go
  server to client only and are checked (version, direction, sizes, ids, factors finite and above 0) before anything is
  applied. A host draws its own world's shapes directly; a session change clears them.
- **Drawn size** (`visuals.body_scale`, client): kiln.visuals wraps the client world's `render_transform`,
  `render_transform_with_teleport` and `render_transform_init` programs (AFTER, `systems.wraps.client`) once the first shape
  arrives, and sets a shaped entity's `RenderTransform` scale to the one scale the game would draw it at (its
  `CurrentTransform` scale) times the shape's height, the same on all three axes. Only the client world's draw copy
  changes: the game's transform, the save and the server are untouched. Worn equipment, held items and other slot
  attachments follow, because the animation's slot matrices read that transform (RE: character-editor-body.md R4).
  This draws the height on all three axes. Since 0.2.0-dev.33.34 `Width` and the
  [proportions](appearance.md#proportions-since-020-dev3334) are drawn as bone sizes (`visuals.body_proportions`), sent
  on `kiln:body-proportions`; not yet seen in a real game. On 0.2.0-dev.33.18 and .19, unequal axes could move a weapon off the hand because the model used one
  scale while the hand followed all three ([draw path](../../re/character-editor-body.md), section 3.1).
- **Feet on the ground** (`visuals.body_feet`, client, since 0.2.0-dev.33.42): the game's foot solver expects the ground's
  normal to be one long, and on a body drawn at another size it isn't. Before, a shaped player stood up to a few
  centimetres above level ground from a height of about 1.015 on, and slopes and steps came out wrong at every other
  height. Two links around the game's own functions put it right for entities with a shape, players and creatures;
  everybody else's pose stays the game's. Where they can't be linked, the size is drawn all the same and one warning says so.
  Measured with the game's own functions, called outside the game; not yet seen in a real game
  (RE: [character-editor-body.md](../../re/character-editor-body.md), section 3.10).
- **Held items under unequal axes** (`visuals.body_attach`, client): with a `World.SetTransformScale` with unequal axes
  (a body shape no longer draws unequal axes), the game splits a held item's slot matrix into a rotation and one scale
  z-axis first, which tilts the item out of the hand (about 30° at X/Z 1.3, Y 0.75; RE: character-editor-body.md 3.8).
  While a client program sees a holder whose drawn scale has unequal axes, kiln.visuals observes the `slotWorld` tap
  (`visuals.slotAttachment`) and redoes that split along the hand (y first, uniform scale the matrix's cube root of its
  determinant), so the grip axis follows the hand. A slot matrix whose axes are equal is left as the game made it, and
  with no unequally scaled holder the tap is not linked (before the first link nothing is patched; after it the
  gate's patch stays and returns at once). Known limit (bug-body-scale-3319): the game draws such a body at its largest axis, so the
  hand the slot follows is not the drawn hand; the tap turns the item but the item still sits at the per-axis hand.
- **Labels** (`visuals.body_labels`, client): a Kiln client program (`kiln_visuals_body_labels`, writes `UiOffsets`)
  scales a shaped entity's health bar and interaction prompt offsets by `Labels`, from a copy of the game's values; factor
  1 puts the game's back. It runs only when a shape changed and every 20 steps while anything is shaped. It joins the next
  client world after kiln.visuals is ready.
- **Colliders** (`visuals.body_colliders`, server and hosted server world): a lazy BEFORE subscription on
  `visuals.bodyShapeBuilder` (`body/ShapeBuilder`) passes a thread-local copy of the 32-byte collider pose with its scale
  multiplied by `BodyShape.Colliders`, updates the record's cached scale and forces a Jolt shape rebuild when the scale
  changes. `CurrentTransform.scale` is never written, so players without Kiln never see the size. On hosted clients,
  BEFORE/AFTER wraps on `KILN_WORLD_SERVER`'s `collider` and `move_colliders` identify the server `ColliderWorld*` so
  `collider_client` (which already reads `RenderTransform`) is left alone. When a factor returns to 1, the entry stays
  armed as reset-pending so the Jolt shape rebuilds back to 1 before disarming. The game's collider mirror (a second
  collider world that copies nearby colliders) takes the source collider's scale, which already carries the factor, so
  Kiln never multiplies a mirror record again; it only rebuilds one when the source's scale changed.
- **Step height and movement collider** (`visuals.body_step`, server and client prediction): a lazy BEFORE subscription on
  `rules.resolveActorCollider` (`rules/ResolveActorCollider`) replaces `arg5` (`{Locomotion*, MovementColliderConfig*}`)
  with a thread-local 2-pointer array pointing to a scaled copy of `keen::ecs::MovementColliderConfig` (`width` and `height`
  by `Colliders` with safe sweep/division floors; `maxStepHeightVoxels` and `maxStepHeightProps` by `Step`). The shared
  iterator array and template config are never written.
- **Camera** (`visuals.body_camera`, client): a lazy AFTER subscription on `visuals.cameraEvaluateProfile`
  (`body/CameraEvaluateProfile`) scales the local player's evaluated 3C camera profile (`pivot_y`, `local_xy`, `local_z`
  and boom `distance`, leaving FOV and anchor untouched and keeping first-person distance 0 at 0) before state blending
  and camera collision raycasts.
- **Native**: `KilnVisualsApi.body_shapes` (v2 table, 136 bytes) holds drawn rows (`KilnVisualsBodyShape`: entity,
  height, width, labels); `kiln.internal.body_physics` v1 (`KilnBodyPhysicsApi`, 24 bytes, `KilnBodyPhysicsShape`, 16
  bytes, `SERVER` and `CLIENT` scopes) holds collider, step and camera rows. Both use lock-free double-buffered tables
  with newest-wins across owners, up to 1024 shaped entities. Managed code uses `CharacterBody`, not the tables directly.
- **Not changed**: `CurrentTransform.scale` and saves (players without Kiln see the game's size, but meet the server's
  scaled colliders and step height: [what they experience](appearance.md#body-shape)); in-game previews (drawn at the game's
  size); carried riders (`client_entity_attachment`). A client whose kiln.visuals lacks `body_shapes` or
  `kiln.internal.body_physics` (an older native core) logs that the missing part stays at the game's size.

## Held-weapon mesh glow (since 0.2.0-dev.33.10)

Use `Visuals.SetHeldGlow` and `Visuals.ClearHeldGlow` with `WeaponGlow` (`Visuals.HeldGlowCapability` / `"visuals.held_glow"`) to render a lasting, arbitrarily tinted, per-entity HDR emissive glow directly on an entity's held weapon mesh (`HandR` and `HandL`, including bows, two-handed weapons, staves, wands, and both blades of dual-wield daggers) without altering item stats, saves, shields, armour, or vanilla clients.

- **Server-authoritative & replicated**: Replicated automatically to ready Kiln clients over `kiln:visuals_glow` v1 (`required: false`), including late joiners and players entering streaming range. Vanilla clients ignore it safely. Dedicated servers report `Visuals.HeldGlowAvailable` as `true` so server mods can set and replicate glows to Kiln clients.
- **Auto-clear on unequip**: With `WeaponGlow.ClearOnUnequip` set to `true` (the default), the server automatically clears the glow when the player unequips or switches away from that weapon instance (even to another copy of the same item type). Pass `clearOnUnequip: false` to keep the glow across weapon swaps.
- **Priority & local preview**: Higher `WeaponGlow.Priority` wins across mods; `Visuals.SetLocalHeldGlowPreview` / `Visuals.ClearLocalHeldGlowPreview` provide client-only preview on the local player; `Visuals.EffectiveHeldGlow` and `Visuals.HeldGlowChanged` expose effective state and changes.
- See [Held-weapon mesh glow](../modding/held-weapon-glow.md) for a complete elemental enchantment example and client configuration notes.

## Character overlays (since 1.0)

`Visuals.SetOverlay` lays a mod's image over a whole character: body, armour and everything worn and held. The mod's page is [Character overlays](../modding/character-overlay.md); this is how it works.

| Part | Where |
|---|---|
| Public types and state, server rules, replication, client image cache | `managed/services/Kiln.Visuals/` (`OverlayLayer.cs`, `VisualsOverlayRuntime.cs`, `VisualsOverlayWire.cs`, `VisualsOverlayHost.cs`, `VisualsOverlayNative.cs`) |
| Five entries at the end of `kiln.render`'s table (`overlay_image_create`, `overlay_image_destroy`, `overlay_set`, `overlay_clear_owner`, `overlay_status`) | `native/services/ui/overlay.{h,cpp}`: finds each character's model instances and marks them |
| Images, table pages, bindless slots | `native/services/ui/overlay_store*.{h,cpp}` |
| The shader block | `native/services/ui/shaders/model_overlay.frag`, linked into the game's four model G-buffer fragment shaders by `overlay_patch.{h,cpp}`, in the held-weapon glow's shader swap (`mesh_glow_shader.cpp`) |
| Demand | Kiln.Host tells kiln.ui that an installed mod names `OverlayLayer` (private service `kiln.internal.ui.overlay`); a native mod's first overlay call counts the same way if it comes early enough. A later one leaves `kiln/state/character-overlays.wanted`, which counts at the next start; a joined client does the same when its server shows overlays it can't draw |

- **One swap for glow and overlay.** Without a mod that uses overlays, the module handed to the driver and what the patch records on disk are the glow's alone, byte for byte. With one, a shader the overlay linker refuses gets the glow alone; a driver that refuses the combined pipeline gets the game's module, and the next start links the glow alone.
- **Instances.** An instance names its row in unused top bytes of `albedoTintDefaultColors`, behind the glow's otherwise-zero bits; a fade rewrites the row's table image, not the instances.
- **Native mods** can call the five `kiln.render` entries directly (`KilnRenderOverlayLayer`, `kiln_render.h`). `overlay_status` answers whether overlays work and why not.
- Evidence and the shader's inputs: [client rendering](../../re/client-render.md#whole-character-overlay-client-27410447).

## A thing in the hand for a few seconds

Showing an item in a player's hand for a moment (an apple held out to a horse) is an override with an end the mod gives it
itself. Nothing in the inventory changes, and the weapon is back as soon as the override is cleared.

```csharp
private readonly Dictionary<EntityId, int> offers = [];

private async Task Offer(EntityId player, ItemId treat)
{
    if (!Visuals.Available) return;
    var mine = offers.GetValueOrDefault(player) + 1;
    offers[player] = mine;
    Visuals.Set(player, VisualOverride.Show(VisualSlot.MainHand, treat, priority: 100, flags: VisualOverrideFlags.ApplyWhenEmpty));
    await Task.Delay(TimeSpan.FromSeconds(3));                                // comes back on the tick thread
    if (offers[player] == mine) Visuals.Clear(player, VisualSlot.MainHand);   // not when a newer offer took over
}
```

- Everyone sees it, a game without Kiln too (what is in the hand is a server entity). What the player hits with is still
  their own weapon.
- The weapon comes back when the mod clears the override, when the mod unloads and when the player leaves. A death or a
  teleport does not end it: the mod's end time does.
- The item needs a model for the hand. Weapons, tools, shields and torches have one. Most foods and materials have only an
  icon and a model on the ground, and leave the hand empty: give the mod an item of one of those classes with the model it
  should show ([item blocks](../modding/item-blocks.md)).
- Not while sitting, riding, sleeping, climbing, gliding or swimming: the game draws nothing in the hand then, whatever
  is set.

## Colour and glow of one creature (since 0.2.0-dev.33.28)

`Visuals.SetModelColors` gives one creature its own tint and glow while it lives: a horse whose armour glows, a boss that
turns red as it gets angry. Server only; every player with this Kiln sees it, and a game without Kiln or with an older one
shows the creature as the game draws it.

```csharp
// Plates that swell and fall about once a second, together on every player's screen. Set once: nothing is sent while
// they beat.
private void Armoured(EntityId horse)
{
    if (!Capabilities.Is(Visuals.ModelColorsCapability)) return;
    Visuals.SetModelColors(horse, new ModelColors
    {
        Glow = new Color(255, 140, 50),
        Pulse = new ModelPulse(Low: 0.35f, Seconds: 1f),
    });
}

// A glow that follows how fast it goes: dark standing, full at a gallop. Four calls a second are enough.
private void Speed(EntityId horse, float share)   // 0 standing .. 1 at full speed, the mod's own number
{
    if (!Capabilities.Is(Visuals.ModelColorsCapability)) return;
    var full = Math.Clamp(share, 0f, 1f);
    Visuals.SetModelColors(horse, new ModelColors
    {
        Glow = new Color((byte)(255 * full), (byte)(150 * full), 0),
        FadeSeconds = 0.25f,
    });
}

private void Calm(EntityId horse)
{
    if (!Capabilities.Is(Visuals.ModelColorsCapability)) return;
    Visuals.ClearModelColors(horse, fadeSeconds: 1f);
}
```

- **Both numbers multiply what the model already has.** White leaves it as drawn, darker dims it, nothing gets brighter
  than the material was made. `Glow` works on the material's `emissive`: a material without one never glows. So cook the
  material with its **brightest** glow and turn it down from the mod (`new Color(0, 0, 0)` for no glow).
- **By day and by night.** A glow is light the surface gives off: it stands out at night and in the dark, and by day it
  is easier to miss. How much it follows the camera's exposure is the material's `exposure`
  ([materials](../modding/materials.md)). `Tint` shows at any hour.
- **A material, or this?** The material's `emissive` and `tint` are cooked into the model and are the same on every
  creature that uses it. `SetModelColors` is for one creature, and can change while it lives.
- **`SetHeldGlow`, or this?** [`Visuals.SetHeldGlow`](#held-weapon-mesh-glow-since-020-dev3310) puts a light of any
  colour and strength on the weapon in somebody's hand, also on plain steel. `SetModelColors` adds no light: it turns down
  what the creature's own material gives off, and leaves what the creature holds alone. Both work at the same time.
- **How often to call.** Call it when something changes, or every step if that is easier: a client is sent at most about
  four changes a second for one creature and eases between them. For a value that follows speed, four calls a second with
  `FadeSeconds = 0.25f` look smooth. For a glow that swells and falls, do not call at all: `Pulse` beats on every client
  by itself.
- **How long.** Until `ClearModelColors`, its `Duration`, the mod's unload, or the creature is gone; a dead creature's
  body keeps it. A later entity with the same id does not get it. Nothing is saved: set it again after a load.
- **Two mods on one creature.** The higher `Priority` shows, at the same priority the later call (what shows is
  worked out once a step, so two mods that both call every step do not make it flicker); when it ends the other one comes
  back, eased. `Visuals.ModelColorsOf` says what shows and whether it is the calling mod's.
- It colours the creature's own model, all of it at once (there is no choosing one material). Not a player's or a
  villager's body (the game puts those together from parts; a character that is one model takes it), and not the things
  attached to the creature (a saddle that is an attachment keeps its own look). Until 0.2.0-dev.33.31 it showed only on
  the few creatures the game draws again in every step.
- Objects: chests, doors, Flame Altars and the bigger machines (a charcoal kiln) should take it too. Plain props (most
  furniture, the Workbench) and voxel builds do not: the game draws them once and never comes back to them.
  `Visuals.ModelColorsOf` still gives back what you set on one, because the server doesn't draw and can't tell.
- A colour that hasn't shown on an entity in your game's world after a few seconds gets one line in `kiln.log` that says
  why (`model colours: entity ...`). All of this is read from the game's code and files: nobody has seen it in the game yet.
- A dedicated server reports `Visuals.ModelColorsAvailable`; on a client it is off when the game's drawing could not be
  hooked. A change goes over `kiln:visuals_colors` v1 (`required: false`), and a player who joins is sent every coloured
  creature.

## Show an extra slot's item (since 1.0)

The slot still needs a game check.

An [extra equipment slot](../modding/inventory.md#extra-equipment-slots) of your mod can be a cosmetic slot. One call says where its
item is shown, and Kiln follows the slot from then on: when a player joins, changes the item, empties the slot or leaves.

```csharp
if (Capabilities.Is("items.storage"))
{
    var circlet = Items.RegisterEquipmentSlot("circlet", "Circlet", circletItem, StorageFilter.Items(circletItem), group: "Appearance");
    Visuals.SetSlotLook(circlet, VisualSlot.Head);
}

// for a glider there is one slot for all mods, Kiln's own
Visuals.AddGliderSlot();
```

- Register links on the server. On a client joined to another server, `SetSlotLook` does nothing,
  `ClearSlotLook` returns false and `AddGliderSlot` returns null. `SlotLookOf`, `SlotLooks` and `GliderSlot` read local
  registrations. The server sends the winning looks and the player's sheet (`Items.LocalExtraEquipment`).
- It works for the five armour slots, `Shield`, `MainHand`, `Glider` and `Cloak`. The worn item keeps its stats, and only its look changes.
- Every `Visuals.Set` of a mod wins over it, whatever its priority. It wins over the colours of the worn item ([precedence](#precedence)).
  The shown item keeps its own dye and colours.
- When several extra slots show in the same place, the first one with an item wins, in the order of the character sheet.
- With nothing worn in that place nothing is shown, unless you pass `VisualOverrideFlags.ApplyWhenEmpty`. Without a worn glider
  nobody glides, whatever a cosmetic slot holds.
- A change shows within about half a second. A wing is made when a glide starts, so a new glider shows from the next glide on.
- The link ends when your mod or the slot's mod unloads, or with `ClearSlotLook`. The item stays in its slot, and what happens to it
  when a mod goes away is the [extra slots' own rule](player-storage.md#saving-travel-removal-and-trust).
- Players without Kiln see swapped weapons, shields and gliders of the game too, because the server makes them. Armour shows on Kiln
  clients only, like every armour override.

`Visuals.AddGliderSlot()` gives every player Kiln's slot for a glider that is only looked at. Call it in `OnLoad` and don't check whether
another mod did: there is never a second one. It takes any glider, the game's, a mod's or a
[cosmetic one](../modding/cosmetics.md#a-cosmetic-glider). It stays while any requester is loaded. After the last one unloads,
Kiln waits 1,800 server steps for a reload, then [tries to return the item](player-storage.md#saving-travel-removal-and-trust).
If registration has to wait, read `Visuals.GliderSlot` later and check `slot.Status(player).Restored` before using it.
`Visuals.AddCloakSlot()` is the same for a [cloak](../modding/cosmetics.md#a-cloak), read back with `Visuals.CloakSlot`. Only the mods'
own cloaks fit. An explicit request opens the slot even before any are defined. Until then it accepts nothing. `VisualSlot.Cloak` is
Kiln's own. It is drawn beside the chest piece and needs nothing worn in its place. Its overrides have owners and priorities like
every slot's, and go to clients with the body parts (`kiln:body-parts`). A Kiln 1.0 client with the cloak's mod draws them;
a 33.x client has no such cloak and draws none.

Mods can't redirect Kiln's links. Players without Kiln have no box. A 33.x client with extra-slot support can use the existing
sheet protocol with English labels. On a 33.x server there is no shared cosmetic slot.

### Worn or shown

| Ask | Answer |
|---|---|
| `Items.Equipped`, `player.Equipment`, `PlayerGlideEvent.Glider` | the **worn** glider: it flies, with its stats |
| `PlayerGlideEvent.ShownGlider` | the shared wing's item when the start was observed, including the worn one if no override applied. The end event remembers that item. A joined client uses the server look it has received so far |
| `Visuals.Effective(entity, VisualSlot.Glider)` | the local winner right now, including a try-on, or null for no override. A change in mid-air does not replace the open wing |
| `Visuals.GliderSlot?.Equipped(player)` | the glider in the cosmetic slot, shown or not |
| `GliderWing.Of(entity)` | no item: the turn a mod gave the wing |

Two events tell of a change. Worn: `PlayerEquipmentChangedEvent`. Cosmetic: `ExtraEquipmentChangedEvent`, also when a player joins with
something in the slot.

## Replication (`kiln:visuals` v1, `kiln:visuals2`, `kiln:visuals3`, `kiln:visuals4`)

- Opened automatically at startup by `VisualsStartup` as `Network.Channel("kiln:visuals", "1", required: false)`, and
  since 0.2.0-dev.32.35 `Network.Channel("kiln:visuals2", "1", required: false)` beside it.
- A peer with `kiln:visuals2` gets every frame in format 2 (format 1 with `KEEP` entries and 12 colour bytes after each
  entry that has `COLORS`) on that channel only. A peer with only `kiln:visuals` (Kiln before 0.2.0-dev.32.35) gets format
  1 frames: `KEEP` entries become "no override", colours are dropped. A format 1 frame is held to format 1's rules
  (no `KEEP`, no colours), whichever channel it came on. A new client's join snapshot comes from the newest channel the
  peer negotiates only.
- A client whose kiln.visuals has no v2 table (a mismatched native core) applies format 2 frames without the colours.
- Since 0.2.0-dev.33.17 `Network.Channel("kiln:visuals3", "1", required: false)` carries format 3 (the 5 body slots with a
  16-bit slot mask), and `Network.Channel("kiln:visuals4", "1", required: false)` carries format 4 (all 26 slots
  including `VisualSlot.BodyHead`..`VisualSlot.BodyFeet` with a 32-bit slot mask). A peer gets every frame in the newest
  format it negotiates; peers on older formats receive downgraded frames with unsupported slots omitted.
- Since 0.2.0-dev.33.18 `Network.Channel("kiln:bodies", "1", required: false)` carries body shapes, apart from the slot
  frames ([Body shapes](#body-shapes-since-020-dev3318-experimental-kilnx037)).
- When a Kiln client becomes ready, the server pushes a compact binary full snapshot (chunked when large; a static 4-byte reset frame when empty).
- Subsequent winning changes broadcast compact binary deltas (or `ClearEntity` when an entity has no active overrides left).
- In hosted single-player or co-op games (`Client.IsHosting`), the host client shares the same native `kiln.visuals` table as the server and is skipped during broadcasts so sync entries are never duplicated.
- On `PlayerLeftEvent` or entity despawn, stale entries are purged automatically and `ClearEntity` is broadcast.
- Since 1.0 `Network.Channel("kiln:visuals_overlay", "1", required: false)` carries character overlays, server to client:
  styles (a mod's image path and look, with the file's SHA-256), then each entity's layers, with a full snapshot when a
  client becomes ready. Images are not sent: a client draws from its own copy of the mod's file.
- All incoming `kiln:visuals` frames are strictly validated (direction, version, bounds, slots, modes, flags, zero-id checks, and 4-byte transport padding) before any native write; malformed frames are rejected with zero side effects.

## Capabilities

| Row | Constant | Scope | Meaning |
|---|---|---|---|
| `kiln.visuals` | (service table) | Client and server | `kiln-visuals.dll` table is loaded (v1; v2 with colours since 0.2.0-dev.32.35) |
| `visuals.equipment` | `Visuals.EquipmentCapability` | Client and server | `ResolveEquipmentVisuals` hook active (`Visuals.Available`) |
| `visuals.glider` | `Visuals.GliderCapability` | Client and server | `ResolveSpawnEntityRequest` glider mid-hook active (`Visuals.GliderAvailable`) |
| `visuals.sync` | `Visuals.SyncCapability` | Client and server | `kiln:visuals` v1 synchronization available (`kiln.visuals` and `kiln.net`) |
| `visuals.colors` | `Visuals.ColorsCapability` | Client and server | Since 0.2.0-dev.32.35: kiln.visuals v2 with its equipment hook in and `ItemInfo`'s colour fields found in the type data (`Visuals.ColorsAvailable`). Lowered when the managed side finds no v2 table. Per-item colours also need `saves.instance_data` |
| `visuals.body` | `Visuals.BodyCapability` | Client and server | Character looks (KILNX037): hairstyle and beard items and hiding (`VisualSlot.Hair`, `Beard`; `Visuals.BodyAvailable`) |
| `visuals.body_parts` | `Visuals.BodyPartsCapability` | Client and server | Character looks (KILNX037): humanoid body-part overrides and hiding (`VisualSlot.BodyHead`..`VisualSlot.BodyFeet`; `Visuals.BodyPartsAvailable`) |
| `visuals.body_colors` | `Visuals.BodyColorsCapability` | Client | Character looks (KILNX037): skin, eyebrow and eye colours drawn (`bodyColors` tap). Off on a server (wrong side): the colours are kept and sent |
| `visuals.hair_colors` | `Visuals.HairColorsCapability` | Client | Character looks (KILNX037): hair and beard colours drawn (`hairGradient` tap, `visuals.gradientLookup`). Off on a server, as `visuals.body_colors` |
| `visuals.body_scale` | `CharacterBody.DrawnCapability` | Client | Body shapes (KILNX037): a shaped entity drawn at its size (`render_transform`, `render_transform_with_teleport` and `render_transform_init` wraps). Off on a server (wrong side): the shapes are kept and sent |
| `visuals.body_feet` | (capability row) | Client | Since 0.2.0-dev.33.42, body shapes: the feet of a shaped entity stand on the ground as at the game's own size (`anim/FeetPlanes` and `anim/PawPlanes` links, in only while a shape is drawn). Off on a server (wrong side) |
| `visuals.body_labels` | `CharacterBody.LabelsCapability` | Client | Body shapes (KILNX037): nameplate, health bar and prompt heights follow `Labels` (client program on `UiOffsets`). Off on a server, as `visuals.body_scale` |
| `visuals.body_attach` | (capability row) | Client | Body shapes and `World.SetTransformScale`: held items keep to an unevenly scaled hand (`visuals.slotAttachment` `slotWorld` tap, linked only while a holder's drawn scale has unequal axes). Off on a server (wrong side). |
| `kiln.internal.body_physics` | (internal service table) | Client and server | Body shapes (KILNX037): internal `KilnBodyPhysicsApi` v1 table feeding server colliders, movement collider/step height and client camera |
| `visuals.body_colliders` | (capability row) | Client and server | Body shapes (KILNX037): server Jolt colliders follow `Colliders` (`visuals.bodyShapeBuilder` BEFORE hook, without writing `CurrentTransform.scale`; hosted clients separate server `ColliderWorld*` via server program wraps) |
| `visuals.body_step` | (capability row) | Client and server | Body shapes (KILNX037): movement collider width/height (`Colliders`) and step-up height (`Step`) via per-entity `MovementColliderConfig` copy on `rules.resolveActorCollider` (server and client prediction) |
| `visuals.body_camera` | (capability row) | Client | Body shapes (KILNX037): local player's 3C camera pivot height, local offset and boom distance follow `Camera` (`visuals.cameraEvaluateProfile` AFTER hook). Off on a server (wrong side) |
| `visuals.overlay` | `Visuals.OverlayCapability` | Client and server | Since 1.0: character overlays (`Visuals.OverlayAvailable`). A server keeps and sends them; a client also draws them, which needs the shader block (row `ui.model_overlay`; its reason says why it is off, such as a restart) |
| `visuals.held_glow` | `Visuals.HeldGlowCapability` | Client and server | Since 0.2.0-dev.33.10: held-weapon mesh glows (`Visuals.HeldGlowAvailable`). Active on dedicated servers (replication over `kiln:visuals_glow` v1) and on Kiln clients when `ui.mesh_glow` is active |
| `visuals.model_colors` | `Visuals.ModelColorsCapability` | Client and server | Since 0.2.0-dev.33.28: tint and glow of one creature's model (`Visuals.ModelColorsAvailable`). Active on dedicated servers (`kiln:visuals_colors` v1) and on Kiln clients when `ui.model_colors` is active |

## Read it back

What a mod sets here, it can read back by the same key (API contract, section 5; since 0.2.0-dev.33.23):

- `Visuals.SetLocalPreview` / `ClearLocalPreview` / `ClearAllLocalPreview` → `Visuals.Effective(entity, slot)` (the preview is part of the effective look).
- `Visuals.SetLocalHeldGlowPreview` / `ClearLocalHeldGlowPreview` → `Visuals.EffectiveHeldGlow(entity)`.
- `Visuals.SetOverlay` / `ClearOverlay` / `ClearOverlays` → `Visuals.OverlayOf(entity, key)`, `Visuals.OverlaysOf(entity)`.
- `Visuals.SetLocalOverlayPreview` / `ClearLocalOverlayPreview` → `Visuals.LocalOverlayPreview(key)`.
- `Visuals.SetModelColors` / `ClearModelColors` → `Visuals.ModelColorsOf(entity)`.
- `Visuals.SetSlotLook` / `ClearSlotLook` → `Visuals.SlotLookOf(slot)`, `Visuals.SlotLooks`.
- `Visuals.AddGliderSlot` → `Visuals.GliderSlot`.
- `Visuals.AddCloakSlot` → `Visuals.CloakSlot`.
