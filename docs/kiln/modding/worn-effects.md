# Effects on what a player wears

Since Kiln 1.0. How a mod plays an effect on an open wing, on a guard that takes a hit, or for as long as somebody wears a
certain kind of armour. It needs four things, and each is one call or one event:

| You want to know | Ask | Hear about it | Where |
|---|---|---|---|
| what a player is **seen** in, and which entity to play on | `Visuals.Seen(player, slot)` | `SeenGearChangedEvent` | server and client |
| what a player **has on** | `player.Equipment` | `PlayerEquipmentChangedEvent` | server; a joined client for its own player |
| that a guard took a hit, or broke | - | `HitBlockedEvent` | server and host |
| that somebody parried | - | `AttackParriedEvent` | server and host |
| whose armour a piece is | `Items.Get(id)?.Class` | - | server and client |
| what a body sounds like when it is hit | `Combat.BodyMaterial(player)` | - | server and client |

None of it changes the game, and nothing is watched while no mod listens.

## All of it in one mod

A glow on both tips of the wing while it is open, a flash where a guard takes a hit, and a loop around everybody who wears a
mage's chest piece. It runs on the server; players with Kiln see it.

```csharp
using Kiln;

public sealed class WornEffects : Mod
{
    private static readonly VfxId WingGlow = VfxId.Named("my-mod", "wing_glow"), MageAura = VfxId.Named("my-mod", "mage_aura"),
        BlockFlash = VfxId.Named("my-mod", "block_flash"), GuardBreak = VfxId.Named("my-mod", "guard_break");

    private readonly Dictionary<EntityId, VfxHandle[]> _wings = [];
    private readonly Dictionary<EntityId, VfxHandle> _auras = [];

    // The wing is an entity of its own. Before is the old one, Now the new one or nothing.
    [Subscribe]
    private void OnSeen(SeenGearChangedEvent e)
    {
        if (e.Slot != VisualSlot.Glider) return;
        if (_wings.Remove(e.Player, out var old))
            foreach (var glow in old) Vfx.Stop(glow);
        if (e.Now.IsShown)
            _wings[e.Player] = [Vfx.PlayOn(WingGlow, e.Now.AttachTo, Slot.HandL), Vfx.PlayOn(WingGlow, e.Now.AttachTo, Slot.HandR)];
    }

    // A broken guard is the same event with GuardBroken, not a second one.
    [Subscribe]
    private void OnBlock(HitBlockedEvent e)
    {
        if (e.IsPlayer) Vfx.PlayAt(e.GuardBroken ? GuardBreak : BlockFlash, e.Position);
    }

    [Subscribe]
    private void OnArmour(PlayerEquipmentChangedEvent e)
    {
        if (e.Slot == PlayerEquipSlot.ArmourUpperBody) Aura(e.Player.Entity, e.Now);
    }

    // What somebody already wears when they join is no change, so there is no event for it.
    [Subscribe]
    private void OnJoin(PlayerJoinedEvent e)
    {
        if (e.Player.Equipment is { } worn) Aura(e.Player.Entity, worn[PlayerEquipSlot.ArmourUpperBody]);
    }

    [Subscribe]
    private void OnLeave(PlayerLeftEvent e)
    {
        _wings.Remove(e.Player.Entity);
        Aura(e.Player.Entity, default);
    }

    private void Aura(EntityId player, PlayerItem chest)
    {
        if (_auras.Remove(player, out var old)) Vfx.Stop(old);
        if (Items.Get(new ItemId(chest.Id))?.Class == ItemClass.Mage) _auras[player] = Vfx.PlayOn(MageAura, player, Slot.Pelvis);
    }
}
```

For an effect that goes on until it is stopped, make it a loop and keep the handle, as above. Kiln stops a mod's effects when
the mod unloads.

## What a player is seen in

`Visuals.Seen(player, slot)` answers for `Head`, `UpperBody`, `Arms`, `LowerBody`, `Feet`, `Shield`, `MainHand` and `Glider`. A
look a mod set wins over the vanity piece, and the vanity piece over the armour. `SeenGear.State` keeps two things apart that
look alike:

- `Empty`: Kiln read it, and nothing is seen there. The slot is empty or hidden, or the wing is closed.
- `Unknown`: it can't be read now. The player is gone, still loading, or too far away for this client.

**Play an effect with `AttachTo` and `AttachSlot`.** That pair is right for every slot, on a server and on a client:

| Slot | `Entity` | `AttachTo`, `AttachSlot` |
|---|---|---|
| an open wing | the wing | the wing, its root. Or name one of its slots, see below |
| a weapon, a shield | the weapon or the shield | the player, on the part of the body it hangs on now: a hand, an arm, a place on the back |
| armour | the player (a few stiff headpieces are an entity of their own) | the player, on the part it covers; the right one of two |

A weapon and a shield have no slots, and a server doesn't know where in the world they are. That is why `AttachTo` is the
player there.

### The wing

- It appears about 0.15 seconds into a glide and is gone after it. `PlayerGlideEvent` says that a glide starts or ends;
  `SeenGearChangedEvent` says that there is a wing to play on.
- Its slots: `Pelvis` (the middle, about a metre above its root), `HandL` and `HandR` (0.54 m out to each side), `FootL` and
  `FootR` (low, 0.16 m to each side). Every other slot is its root. For any other place use an `Offset`.
- **In other players' games.** The server sends the entity and the place where it was. Each player's game puts the effect on
  its own copy of the wing if it has one close to that place, and it moves with the wing from then on; else a short effect
  plays where the wing was, and a lasting one on a fast wing doesn't play ([`Vfx.PlayOn`](../services/vfx.md)).
- **If every player has your mod,** you can listen on the client instead: each game then finds the wing itself, also the one of
  a player who comes near in the middle of a glide.
- **When the wing closes,** its entity goes and what plays on it ends with it. `SeenGearChangedEvent` comes with `Now` empty.
  Stop your handles then, as the example does, or keep an effect alive for a moment by playing its ending with `PlayAt`.

### The event

`SeenGearChangedEvent` comes at most 4 steps after a change: a piece put on or off, a vanity piece, a look a mod set, a weapon
drawn or put away, a wing opened or closed. It also comes for what somebody is seen in when they join or come near (`Before` is
`Unknown`), and when they leave (`Now` is). A mod that starts to listen while another one already does gets nothing for what is
there already: ask `Visuals.Seen` once.

## Blocks and parries

`HitBlockedEvent` and `AttackParriedEvent` come after the fact and change nothing: see
[blocks and parries](../services/combat.md#blocks-and-parries-since-kiln-10). They exist on the server and on a host only, so
play the effect from there. With `Vfx.PlayAt` at `Position` it is where the two met; `Vfx.PlayOn(effect, e.Blocker, Slot.ArmL)`
puts it on the arm that holds a shield.

## Whose armour it is

`Items.Get(new ItemId(e.Now.Id))?.Class` is `Warrior`, `Mage`, `Ranger` or `None`. `None` means **the game names no class**, not
"for everybody": it is so for all vanity
pieces, gliders and weapons, for some shields and for some armour sets. A mod that wants those
too keeps a list of items, by id.

- A mod's own items state theirs with [`ItemClass`](item-blocks.md#the-class-of-an-item-since-kiln-10) in the block.
- The registry field is `items.itemClass`, readable and writable. The game uses it for item lists and for what the screen
  shows. We found nothing on the server that reads it, so changing it gives nobody a bonus.
- A skill node's `ClassAlignment` counts differently (0 is the warrior there). `ItemClassNames.FromSkillNode` turns it into an
  `ItemClass`.

`Combat.BodyMaterial(player)` is another question: what the body is made of when something hits it (plate, chain mail, leather),
by the chest piece the player is seen in.

## In a test

The [test kit](unit-tests.md) does all of it without a game:

```csharp
using var kiln = new KilnHarness();
kiln.Load<WornEffects>(new ModManifest("my-mod"));
kiln.Boot();
var ada = kiln.Players.Join("Ada");
kiln.Step();
var wing = kiln.Visuals.OpenWing(ada.Entity, new ItemId(1234));
kiln.Combat.Block(ada.Entity, staminaCost: 20, guardBroken: true);
kiln.Step(4);
kiln.Visuals.CloseWing(ada.Entity);
```

## What nobody has seen yet

Everything here is tested in Kiln's own tests. Nobody has seen in a real game yet: a glow that stays on another player's wing
through a whole glide, the block and parry events with real fights, and whether the game's lists show a changed class at once.
