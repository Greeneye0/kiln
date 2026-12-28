// Made by tools/docs-site/snippets.py from docs/kiln/modding/worn-effects.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_worn_effects_1
{
    using Kiln;
#line 26 "docs/kiln/modding/worn-effects.md"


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
#line default
}

namespace DocSnippets.docs_modding_worn_effects_2
{
    using static DocSnippets.docs_modding_worn_effects_2.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 100 "docs/kiln/modding/worn-effects.md"
foreach (var slot in Enum.GetValues<VisualSlot>())
    if (Visuals.Seen(player, slot) is { IsShown: true } seen) Log.Info(seen.ToString());
// UpperBody: Fur Chest (Armor_T0_Fur_Chest, 0x45458b76; OnBody ...
#line default
        }
    }
}

namespace DocSnippets.docs_modding_worn_effects_3
{
    using static DocSnippets.docs_modding_worn_effects_3.Stubs;
    internal static class Stubs
    {
        public static Player player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 114 "docs/kiln/modding/worn-effects.md"
bool seen = Visuals.Seen(player.Entity, VisualSlot.Head).Is("my-mod:frost_crown");
bool worn = player.Equipment?[PlayerEquipSlot.ArmourHead].Is("my-mod:frost_crown") == true;
#line default
        }
    }
}

namespace DocSnippets.docs_modding_worn_effects_4
{
    using Kiln;
#line 129 "docs/kiln/modding/worn-effects.md"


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
#line default
}

namespace DocSnippets.docs_modding_worn_effects_5
{
    using Kiln.TestKit;
    using Xunit;
    public sealed class WornEffects : Mod { }
    public sealed partial class SnippetTest
    {
        public void Run()
        {
#line 265 "docs/kiln/modding/worn-effects.md"
using var kiln = new KilnHarness();
kiln.Load<WornEffects>(new ModManifest("my-mod"));
kiln.Boot();
var ada = kiln.Players.Join("Ada");
kiln.Step();
var wing = kiln.Visuals.OpenWing(ada.Entity, new ItemId(1234));
kiln.Combat.Block(ada.Entity, staminaCost: 20, guardBroken: true);
kiln.Step(4);
kiln.Visuals.CloseWing(ada.Entity);
#line default
        }
    }
}
