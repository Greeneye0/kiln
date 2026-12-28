// SPDX-License-Identifier: MIT
// The full-screen Equipment Manager (Settings > Kiln, off by default) as shell scenes (preview.sh --shell-scene equipment...;
// ShellScenes.cs lists them): the page as its visit draws it, over sample slots of three mods, and the button that opens it at
// its place in the game's menu header (the game's own header is not drawn here).
namespace Kiln.UiPreview;

internal static unsafe class EquipmentScenes
{
    /// <summary><paramref name="slots"/> sample slots (up to 32); <paramref name="fits"/>: the backpack has items for them;
    /// <paramref name="open"/>: the slot the page opens at.</summary>
    public static void Page(PlateRun r, int slots, bool fits = true, string? open = null) => Page(r, Sample(slots, fits), open,
        id => Names[(int)(id.Value % (uint)Names.Length)], "Forged in the old smithies below the Pillars of Creation. Its owner is said to have crossed the Shroud twice.",
        "+12 Mana Regeneration\n+3 % Critical Chance");

    /// <summary>The page with Kiln's slot for a glider that is only looked at (1.0), a glider in it or empty.</summary>
    public static void Glider(PlateRun r, bool filled) => Page(r, GliderSheet(filled), CosmeticGliderSlot.FullId,
        id => id.Value == WornGlider ? "Owl Glider" : id.Value == PackGlider ? "Glider" : "Copper Lantern", "A wing to be seen with. It flies like the glider you wear.", "");

    private static void Page(PlateRun r, EquipmentSheet sheet, string? open, Func<ItemId, string> name, string description, string bonuses)
    {
        var view = new EquipmentView
        {
            Name = name,
            Description = _ => description,
            Bonuses = _ => bonuses,
            MoveStatus = static _ => (true, ""),  // as with a server that answers
        };
        view.OpenAt(open);
        Show(r, ui =>
        {
            var pad = UiWidgets.Input.Device == UiInputDevice.Gamepad;
            EquipmentOverlayVisit.Backing(ui);
            NavigationHeader.Draw(ui, pad, "F8", "LS+X");
            view.Draw(ui, sheet, pad, true, static () => false);
        });
    }

    /// <summary>The button of the game's menu header, alone on the screen (<paramref name="text"/>: other words than its own).</summary>
    public static void Button(PlateRun r, string? text = null) => Show(r, ui =>
    {
        var label = text ?? KilnText.T("equipment_manager.heading_equipment");
        var pad = UiWidgets.Input.Device == UiInputDevice.Gamepad;
        var prompt = pad ? "LS+X" : "F8";
        EquipmentOverlayVisit.Backing(ui);
        if (EquipmentOverlayArt.Layout(ui, label, prompt, pad) is { } plan) EquipmentOverlayArt.Draw(ui, plan, label, prompt, pad, false);
        else r.Notes.Add("no room for the button");
    });

    private static void Show(PlateRun r, Action<UiDraw> draw)
    {
        var screen = Ui.Screen("Equipment", draw, new UiScreenOptions { FullScreen = true, CloseButton = false, DimBackground = false });
        r.Owned.Add(screen);
        screen.Open();
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
    }

    // Short names, German and French ones as long as they get, and Japanese ones: a mod names its slots as it likes.
    private static readonly string[] Labels =
        ["Ring", "Amulet", "Zusätzlicher Feuerstein-Talisman", "Emplacement de relique ancestrale", "護符", "Charm", "Off-hand", "Belt"];
    private static readonly string[] Groups = ["Rings & Amulets", "Hearth & Home", "Relics of Embervale", "Flamebound"];
    private static readonly string[] Names =
        ["Ring of the Flameborn", "Eternal Acid Bite Ring", "Verzauberter Ring der uralten Wächterin", "Amulet of the Hollow Halls", "炎の護符"];

    // the game's first glider is the picture of the empty slot (Kiln.Visuals, GliderSlots.cs)
    private const uint WornGlider = 201, PackGlider = 301;
    private static readonly uint EmptyGlider = ItemCatalog.ShippedDebugNames().First(static i => i.Debug == "Tool_Glider_T1").Id;

    /// <summary>What a player has whose server runs a mod with a cosmetic glider and one with a lantern: Kiln's slot stands first.</summary>
    internal static EquipmentSheet GliderSheet(bool filled) => new(1, 1,
    [
        new(CosmeticGliderSlot.FullId, CosmeticGliderSlot.Name, CosmeticGliderSlot.Group, new(EmptyGlider), filled ? new(WornGlider) : default, filled ? 1 : 0, 0),
        new("lantern-mod:lantern", "Lantern", "Lantern Mod", new(102), new(202), 1, 0),
    ], [new(new(PackGlider), 1, 0, 1)], ItemsStatus.Done);

    /// <summary>The cosmetic glider's slot alone, as with one mod that has such a piece.</summary>
    internal static EquipmentSheet GliderAlone(bool filled) => GliderSheet(filled) with { Slots = [GliderSheet(filled).Slots[0]] };

    // a chest piece the game calls a cloak is the picture of the empty slot (Kiln.Visuals, CloakSlots.cs)
    private const uint WornCloak = 203, PackCloak = 303;
    private static readonly uint EmptyCloak = ItemCatalog.ShippedDebugNames().First(static i => i.Debug == "Vanity_TX_PactSun_Chest").Id;

    /// <summary>What a player has whose server runs a mod with a cloak, one with a cosmetic glider and one with a lantern.</summary>
    internal static EquipmentSheet CloakSheet(bool filled) => GliderSheet(filled) with
    {
        Slots = [GliderSheet(filled).Slots[0], Cloak(filled), GliderSheet(filled).Slots[1]],
        Pack = [new(new(PackCloak), 1, 0, 2)],
    };

    /// <summary>The cloak's slot alone, as with one mod that has a cloak.</summary>
    internal static EquipmentSheet CloakAlone(bool filled) => CloakSheet(filled) with { Slots = [Cloak(filled)] };

    private static ExtraEquipmentSlotView Cloak(bool filled) =>
        new(CloakSlot.FullId, CloakSlot.Name, CloakSlot.Group, new(EmptyCloak), filled ? new(WornCloak) : default, filled ? 1 : 0, 0);

    /// <summary>The page with Kiln's slot for a cloak (1.0), a cloak in it or empty.</summary>
    public static void Cloak(PlateRun r, bool filled) => Page(r, CloakSheet(filled), CloakSlot.FullId,
        id => id.Value == WornCloak ? "Wool Cloak" : id.Value == PackCloak ? "Travelling Cloak" : id.Value == WornGlider ? "Owl Glider" : "Copper Lantern",
        "Thick wool against the wind of the Nomad Highlands.", "+12 Physical Armor Points\n+60 Health");

    internal static EquipmentSheet Sample(int slots, bool fits)
    {
        var all = new ExtraEquipmentSlotView[slots];
        for (var i = 0; i < slots; i++)
            all[i] = new($"mod{i / 8}:slot{i}", Labels[i % Labels.Length], Groups[i / 8 % Groups.Length], new((uint)(100 + i)),
                i % 3 == 1 ? new((uint)(200 + i)) : default, i % 3 == 1 ? 1 : 0, i % 3 == 1 ? 25 : 0);
        var pack = new EquipmentChoice[fits ? 14 : 0];
        for (var i = 0; i < pack.Length; i++) pack[i] = new(new((uint)(300 + i)), 1, i % 4 * 10, uint.MaxValue);
        return new EquipmentSheet(1, 1, all, pack, ItemsStatus.Done);
    }
}
