# Effects on what a player wears

Since Kiln 1.0. How a mod plays an effect on an open wing, on a guard that takes a hit, or for as long as somebody wears a
certain piece or kind of armour. Each thing it needs is one call or one event:

| You want to know | Ask | Hear about it | Where |
|---|---|---|---|
| what a player is **seen** in, and which entity to play on | `Visuals.Seen(player, slot)` | `SeenGearChangedEvent` | server and client |
| what a player **has on** | `player.Equipment` | `PlayerEquipmentChangedEvent` | server; a joined client for its own player |
| that a guard took a hit, or broke | - | `HitBlockedEvent` | server and host |
| that somebody parried | - | `AttackParriedEvent` | server and host |
| whether a piece is a certain one | `seen.Is("...")`, `item.Is("...")` | - | server and client |
| whose armour a piece is | `Items.ClassOf(id)` | - | server and client |
| what a body sounds like when it is hit | `Combat.BodyMaterial(player)` | - | server and client |

None of it changes the game, and nothing is watched while no mod listens.

"Client" here means the game of a player who joined somebody else's server, too.

## One piece, its own effect

A table from item to effect. The loop runs for as long as the piece is seen on somebody, and stops when it is taken off, covered
or hidden. The wearer of one certain piece also gets an effect when they are hit and when they block.

```csharp
using Kiln;

public sealed class PieceEffects : Mod
{
    private const string Crown = "my-mod:frost_crown";

    private static readonly (string Item, VfxId Loop)[] Loops =
    [
        ("Armor_T0_Fur_Chest", VfxId.Named("my-mod", "warm_air")),   // a piece of the game, by its internal name
        ("0x63e9794b", VfxId.Named("my-mod", "sparks")),             // by its id
        (Crown, VfxId.Named("my-mod", "frost_ring")),                // an item this mod adds
    ];
    private static readonly VfxId Shiver = VfxId.Named("my-mod", "shiver"), IceBlock = VfxId.Named("my-mod", "ice_block");

    private readonly Dictionary<(EntityId Player, VisualSlot Slot), VfxHandle> _playing = [];  // the client's thread only

    // In each player's game, for everybody it has near. The event also comes for what somebody already wears when they join or
    // come near, so whoever comes later sees every loop too.
    [Subscribe]
    private void OnSeen(SeenGearChangedEvent e)
    {
        if (Client.IsDedicatedServer) return;
        VfxId? loop = null;
        foreach (var (item, vfx) in Loops)
            if (e.Now.Is(item)) loop = vfx;
        Client.Post(() =>
        {
            if (_playing.Remove((e.Player, e.Slot), out var old)) Vfx.Stop(old);
            if (loop is { } play) _playing[(e.Player, e.Slot)] = Vfx.PlayOn(play, e.Now.AttachTo, e.Now.AttachSlot);
        });
    }

    // Hits and blocks are known on the server and on a host. A short effect played there reaches the players near by.
    [Subscribe]
    private void OnHit(EntityDamagedEvent e)
    {
        if (e.Amount > 0 && Visuals.Seen(e.RootTarget, VisualSlot.Head).Is(Crown)) Vfx.PlayOn(Shiver, e.RootTarget, Slot.Chest, lifetime: TimeSpan.FromSeconds(1));
    }

    [Subscribe]
    private void OnBlock(HitBlockedEvent e)
    {
        if (Visuals.Seen(e.Blocker, VisualSlot.Head).Is(Crown)) Vfx.PlayAt(IceBlock, e.Position);
    }
}
```

The mod is `"side": "both"` in `kiln.mod.json`: the server needs it for the hits, each player for the loops. `Client.Post` makes
every game play its own loop, the one of a player who hosts too; played straight from the event, a host would send its loops to
players whose games play them already. A loop played by the server alone works as well, but whoever joins later doesn't see it.

### What a piece can be called

`Is` takes any of these. Capitals don't matter, and the first line that fits decides:

| Name | Example | Good to know |
|---|---|---|
| the id | `"0x63e9794b"`, `"1676245323"` | the same on every machine |
| the internal name | `"Armor_T0_Fur_Chest"` | the same in every language; the safe choice for a piece of the game |
| your own item | `"my-mod:frost_crown"`, `"frost_crown"` | as your block or your code names it; without `my-mod:` it fits every mod's item of that name |
| the name players see | `"Fur Chest"` | the English name works everywhere, the player's language only in that player's game |

- **Several items can share the name players see.** A crafted piece and the same one found in a chest often do. Then all of them
  match. Use the internal name for just one.
- **A name nothing has** is one warning in the log, with the name in it. It comes only once the game's items are read.
- **It is cheap.** Kiln looks a name up once and again when the item list changes. In between it compares ids, so asking at every
  hit or every step is fine.
- `Items.IdsOf("...")` gives the ids behind a name, for a table of your own.

### Finding a piece's name and id

Put the piece on and log what is seen. `SeenGear` writes both names and the id:

```csharp
foreach (var slot in Enum.GetValues<VisualSlot>())
    if (Visuals.Seen(player, slot) is { IsShown: true } seen) Log.Info(seen.ToString());
// UpperBody: Fur Chest (Armor_T0_Fur_Chest, 0x45458b76; OnBody ...
```

In code they are `seen.DisplayName` (the name to show, never empty), `seen.Name` (the internal one, `""` when Kiln knows none) and
`seen.Item`. For any id: `Items.DisplayName(id)` and `Items.NameOf(id)`. To look for a piece by a part of its name, use
`GameItemCatalog.Search("fur chest")` in a player's game and `Items.Search("fur chest")` on a server.

### A cosmetic piece over the armour

What is seen and what is worn are two questions, and you choose which one your effect follows:

```csharp
bool seen = Visuals.Seen(player.Entity, VisualSlot.Head).Is("my-mod:frost_crown");
bool worn = player.Equipment?[PlayerEquipSlot.ArmourHead].Is("my-mod:frost_crown") == true;
```

- `Visuals.Seen` gives **the cosmetic piece** when one covers the armour. An effect that belongs to the look of a piece follows
  this one: it goes away when the piece is covered, and it also comes for a cosmetic item.
- `player.Equipment` gives **the armour under it**. An effect that belongs to what the piece does follows this one. Its event is
  `PlayerEquipmentChangedEvent`. It works on the server for everybody, and in a joined player's game for that player only.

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
        if (Items.ClassOf(new ItemId(chest.Id)) == ItemClass.Mage) _auras[player] = Vfx.PlayOn(MageAura, player, Slot.Pelvis);
    }
}
```

For an effect that goes on until it is stopped, make it a loop and keep the handle, as above. Kiln stops a mod's effects when
the mod unloads. This mod starts its wing glow and its mage loop on the server, so a player who joins or comes near later doesn't
see the ones that already play: [One piece, its own effect](#one-piece-its-own-effect) starts them in each player's game, which
reaches those players too.

## What a player is seen in

`Visuals.Seen(player, slot)` answers for `Head`, `UpperBody`, `Arms`, `LowerBody`, `Feet`, `Shield`, `MainHand`, `Glider` and `Cloak` ([a mod's cloak](cosmetics.md#a-cloak)). A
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
- **When you host,** your own game gets the new wing a moment after the server has it. An effect played on the wing at once waits
  for that, up to a second, and then starts on it.
- **When the wing closes,** its entity goes and what plays on it ends with it. `SeenGearChangedEvent` comes with `Now` empty.
  Stop your handles then, as the example does, or keep an effect alive for a moment by playing its ending with `PlayAt`.

### The event

`SeenGearChangedEvent` comes at most 4 steps after a change: a piece put on or off, a vanity piece, a look a mod set, a weapon
drawn or put away, a wing opened or closed. It also comes for what somebody is seen in when they join or come near (`Before` is
`Unknown`), and when they leave (`Now` is). A mod that starts to listen while another one already does gets nothing for what is
there already: ask `Visuals.Seen` once.

## Blocks and parries

`HitBlockedEvent` and `AttackParriedEvent` come after the fact and change nothing: see
[blocks and parries](../services/combat.md#blocks-and-parries-since-020-dev3342). They exist on the server and on a host only, so
play the effect from there. With `Vfx.PlayAt` at `Position` it is where the two met; `Vfx.PlayOn(effect, e.Blocker, Slot.ArmL)`
puts it on the arm that holds a shield.

## Whose armour it is

`Items.ClassOf(new ItemId(e.Now.Id))` is `Warrior`, `Mage`, `Ranger` or `None`. `None` means **the game names no class**, not
"for everybody": it is so for all vanity
pieces, gliders and weapons, for some shields and for some armour sets. A mod that wants those
too keeps [a list of items](#one-piece-its-own-effect).

- **On a server and on a host** it is `ItemInfo.Class`, with what any mod changed. **In the game of a player who joined a server**
  there is no `ItemInfo`: `Items.Get` is null there. `Items.ClassOf` reads the class from that game's own data, with what the mods
  on that machine changed. A class only the server changed isn't in it, and it is `null` until the game's data is read, a few
  seconds after the start.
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

`kiln.Items.AddItem("Armor_Test_Cap", 1)` gives the game a piece, `kiln.Visuals.Wear` puts it on somebody. An item named after your mod
(`"my-mod.frost_crown"`) is your own, `"my-mod:frost_crown"`. With `Side = HarnessSide.JoinedClient` the names, ids and classes answer as
in the game of a player who joined a server: `Items.Get` is null there.

## What nobody has seen yet

Everything here is tested in Kiln's own tests. Nobody has seen in a real game yet: a glow that stays on another player's wing
through a whole glide, the block and parry events with real fights, whether the game's lists show a changed class at once, and
names and classes asked for in the game of a player who joined a server.
