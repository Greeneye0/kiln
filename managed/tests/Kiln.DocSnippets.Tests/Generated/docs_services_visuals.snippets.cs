// Made by tools/docs-site/snippets.py from docs/kiln/services/visuals.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_visuals_1
{
    using static DocSnippets.docs_services_visuals_1.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static ItemId helmItem => default!;
        public static ItemId dyeItem => default!;
        public static ItemId swordItem => default!;
        public static ItemId gliderItem => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 21 "docs/kiln/services/visuals.md"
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
#line default
        }
    }
}

namespace DocSnippets.docs_services_visuals_2
{
    using static DocSnippets.docs_services_visuals_2.Stubs;
    internal static class Stubs
    {
        public static Villager villager => default!;
        public static ItemId dragonSword => default!;
        public static ItemId buckler => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 58 "docs/kiln/services/visuals.md"
if (Visuals.Available)
{
    Visuals.Set(villager.Entity, [
        VisualOverride.Show(VisualSlot.MainHand, dragonSword, flags: VisualOverrideFlags.ApplyWhenEmpty),
        VisualOverride.Show(VisualSlot.Shield, buckler, flags: VisualOverrideFlags.ApplyWhenEmpty),
    ]);
}
#line default
        }
    }
}

namespace DocSnippets.docs_services_visuals_3
{
    using static DocSnippets.docs_services_visuals_3.Stubs;
    internal static class Stubs
    {
        public static ItemId chestItem => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 77 "docs/kiln/services/visuals.md"
if (Visuals.Available)
{
    Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.UpperBody, chestItem, flags: VisualOverrideFlags.ApplyWhenEmpty));
    Visuals.ClearLocalPreview(VisualSlot.UpperBody);
    Visuals.ClearAllLocalPreview();
}
#line default
        }
    }
}

namespace DocSnippets.docs_services_visuals_4
{
    using static DocSnippets.docs_services_visuals_4.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
        public static ItemId hoodItem => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 98 "docs/kiln/services/visuals.md"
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
#line default
        }
    }
}

namespace DocSnippets.docs_services_visuals_5
{
    public sealed partial class Snippet : Mod
    {
#line 139 "docs/kiln/services/visuals.md"
static void Copper(EntityId player, bool enabled)
{
    if (!Capabilities.Is("items.instances") || !Capabilities.Is("saves.instance_data")) return;
    var item = Items.Held(player);
    if (item.IsNone) return;
    if (enabled) Visuals.SetItemTint(item, new Color(245, 135, 80, 180));
    else Visuals.ClearItemTint(item);
    Color? saved = Visuals.ItemTint(item);
}
#line default
    }
}

namespace DocSnippets.docs_services_visuals_6
{
#line 259 "docs/kiln/services/visuals.md"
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
#line default
}

namespace DocSnippets.docs_services_visuals_7
{
    using static DocSnippets.docs_services_visuals_7.Stubs;
    internal static class Stubs
    {
        public static EntityId player => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 325 "docs/kiln/services/visuals.md"
if (Visuals.Available && Visuals.ColorsAvailable)
{
    Visuals.Set(player, VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(new Color(60, 125, 217))));
    Visuals.Set(player, VisualOverride.HairColor(VisualSlot.Hair, CharacterCatalog.HairColors[3].Id));
}
if (Visuals.Available && Visuals.BodyAvailable)
    Visuals.Set(player, VisualOverride.Hide(VisualSlot.Beard));
#line default
        }
    }
}

namespace DocSnippets.docs_services_visuals_8
{
    public sealed partial class Snippet : Mod
    {
#line 461 "docs/kiln/services/visuals.md"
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
#line default
    }
}

namespace DocSnippets.docs_services_visuals_9
{
    public sealed partial class Snippet : Mod
    {
#line 491 "docs/kiln/services/visuals.md"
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
#line default
    }
}

namespace DocSnippets.docs_services_visuals_10
{
    using static DocSnippets.docs_services_visuals_10.Stubs;
    internal static class Stubs
    {
        public static ItemId circletItem => default!;
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 563 "docs/kiln/services/visuals.md"
if (Capabilities.Is("items.storage"))
{
    var circlet = Items.RegisterEquipmentSlot("circlet", "Circlet", circletItem, StorageFilter.Items(circletItem), group: "Appearance");
    Visuals.SetSlotLook(circlet, VisualSlot.Head);
}

// for a glider there is one slot for all mods, Kiln's own
Visuals.AddGliderSlot();
#line default
        }
    }
}
