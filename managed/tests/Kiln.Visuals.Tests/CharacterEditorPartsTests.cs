// SPDX-License-Identifier: MIT
// Which body parts the figure in the game's character preview wears (0.2.0-dev.33.42): the staged draft's or a previewed look's over the
// character's own, by the rules of Apply; the character's own on its own pages; and that native hears nothing as long as
// nobody has a mod's part.
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed class CharacterEditorPartsTests : IDisposable
{
    private const uint Head = 0x71000001, Chest = 0x71000002, OtherChest = 0x71000003, Tail = 0x71000004, Braid = 0x71000005, Fur = 0x71000006;
    private const uint HeadSlot = (uint)VisualSlot.BodyHead, ChestSlot = HeadSlot + 4;
    private static readonly Guid Ears = new(1, 0, 0, new byte[8]), Belly = new(2, 0, 0, new byte[8]), Coded = new(3, 0, 0, new byte[8]);

    private readonly CharacterEditorTests.FakeEditorHost _host = new() { LocalPlayer = new(10), ClientWorldSession = 1 };
    private readonly Action<IReadOnlyList<PlacedPartDef>> _oldPublish = BodyPlaceCatalog.Publish;
    private ulong _owner = 101;

    public CharacterEditorPartsTests()
    {
        ModLooks.ResetForTests();
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = static _ => { };
        CharacterEditorRuntime.ResetForTests(_host);
        CharacterEditorRuntime.CallerOwnerOverride = () => _owner;
        foreach (var name in new[] { "tail", "back" })
            Assert.True(BodyPlaceCatalog.TryRegister(new ModPlace("m", name, $"m:{name}", name, null, LookUnlock.Always), out _));
        PlacedPart("fox", Tail, "tail");
        PlacedPart("fur", Fur, "back");
        BodyPlaceCatalog.Register(new ModRegion("m", "ears", "m:ears", "Ears", BodyPartSlot.Head, Ears));
        BodyPlaceCatalog.Register(new ModRegion("m", "belly", "m:belly", "Belly", BodyPartSlot.Waist, Belly));
        BodyPlaceCatalog.RegisterSlotRegions("m", "head", Head, ["m:ears"]);
        BodyPlaceCatalog.RegisterSlotRegions("m", "chest", OtherChest, ["m:belly"]);
    }

    public void Dispose()
    {
        StandInItems.Set([]);
        CharacterEditorRuntime.ResetForTests(null);
        BodyPlaceCatalog.ResetForTests();
        BodyPlaceCatalog.Publish = _oldPublish;
        ModLooks.ResetForTests();
    }

    private static void PlacedPart(string name, uint item, string place) =>
        BodyPlaceCatalog.Register(new ModPlacedPart("m", name, item, $"m:{place}", name,
            new PlacedPartDef(item, Number(place), 0, 0, 0, 0, 0, 0, [new(0, Guid.Empty, 0)], []), []));

    private static uint Number(string place) => BodyPlaceCatalog.NumberOf($"m:{place}");
    private static CharacterPresetInfo Preset(int i) => CharacterCatalog.Presets
        .Where(p => p.Offered && CharacterCatalog.IsGameStyle(p.Hair)).ElementAt(i);
    private static CharacterLook Game => Preset(0).Look;
    private static CharacterLook Now => CharacterEditor.CurrentLook!;
    private FigureParts Shown => _host.PreviewParts.Count == 0 ? FigureParts.Game : _host.PreviewParts[^1];
    private static (uint, uint)[] Rows(params (uint, uint)[] rows) => rows;

    private void Wear(PlacedDraw? draw, params (uint Slot, uint Item)[] items)
    {
        _host.Worn = new(items.ToDictionary(i => i.Slot, i => i.Item), draw);
        CharacterEditorParts.WornMayHaveChanged(any: true);
    }

    private void Open(uint mode = CharacterEditorNative.ModeBarber)
    {
        _host.EnqueueOpened(mode, mode == CharacterEditorNative.ModeCreator ? new Guid(1, 2, 3, new byte[8]) : Guid.Empty, "", Game);
        Frame();
    }

    private static void Frame(HudScreen hud = HudScreen.InGame) => CharacterEditorRuntime.OnUiFrame(hud);

    private void Close(bool applied, uint mode = CharacterEditorNative.ModeBarber)
    {
        _host.EnqueueClosed(mode, applied, _host.CharacterGuid, "");
        Frame();
    }

    private void Pick(CharacterLook game)
    {
        game.EncodeComponent(_host.DraftSetup);
        Frame();
    }

    [Fact]
    public unsafe void The_figure_follows_the_reserved_wings_pointer()
    {
        Assert.Equal(184, sizeof(VisualsNative.TablePlaced));
        Assert.Equal(192, (int)Marshal.OffsetOf<CharacterEditorPartsNative.Table>(nameof(CharacterEditorPartsNative.Table.Figure)));
        Assert.Equal(200, sizeof(CharacterEditorPartsNative.Table));
        Assert.Equal(40, sizeof(CharacterEditorPartsNative.Figure));
        Assert.Equal(8, sizeof(CharacterEditorPartsNative.Part));
    }

    [Theory]
    [InlineData(CharacterEditorNative.ModeCreator)]
    [InlineData(CharacterEditorNative.ModeBarber)]
    public void Without_a_mods_part_nobody_is_asked_and_native_hears_nothing(uint mode)
    {
        Open(mode);
        CharacterEditor.SetDraft(Now with { NewProportions = !Now.NewProportions, Shape = BodyShape.Uniform(1.1f) });
        CharacterEditor.SetPreview(Now);
        CharacterEditor.ClearPreview();
        Close(true, mode);
        foreach (var hud in Enum.GetValues<HudScreen>()) Frame(hud);
        CharacterEditorParts.WornMayHaveChanged(any: false);
        Frame(HudScreen.Character);
        Assert.Empty(_host.PreviewParts);
        Assert.Equal(0, _host.WornReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_look_shown_while_its_screen_closes_is_not_on_the_next_one(bool one)
    {
        Open();
        var look = Now.WithPart(BodyPartSlot.Head, new(Head));
        CharacterEditorRuntime.CallerOwnerOverride = () =>
        {
            CharacterEditorRuntime.CallerOwnerOverride = () => _owner;
            Close(false);
            Open();
            return _owner;
        };
        if (one) CharacterEditor.SetPreview(VisualOverride.Hide(VisualSlot.Hair));
        else CharacterEditor.SetPreview(look);
        Assert.Empty(_host.PreviewParts);
        Assert.Empty(_host.Previews);
    }

    [Theory]
    [InlineData(CharacterEditorNative.ModeCreator, true)]
    [InlineData(CharacterEditorNative.ModeCreator, false)]
    [InlineData(CharacterEditorNative.ModeBarber, true)]
    [InlineData(CharacterEditorNative.ModeBarber, false)]
    public void The_figure_wears_the_draft_and_goes_back_when_the_screen_closes(uint mode, bool applied)
    {
        _host.Slot = 3;
        Open(mode);
        CharacterEditor.SetDraft(Now.WithPart(BodyPartSlot.Head, new(Head)).WithPart(BodyPartSlot.Chest, new(Chest)));
        CharacterEditor.SetDraft(Now with { Shape = BodyShape.Uniform(1.1f) });   // the same parts: said once
        Assert.Single(_host.PreviewParts);
        Assert.Equal(Rows((HeadSlot, Head), (ChestSlot, Chest)), Shown.Items);
        Assert.Equal([Ears], Shown.Draw!.Regions);
        Assert.Equal(mode == CharacterEditorNative.ModeCreator ? (ushort)3 : null, Shown.SaveSlot);
        Assert.True(Shown.Own.IsNone);
        CharacterEditor.SetDraft(Now.WithPlace("m:tail", new PlacedPart(new(Tail))).WithoutPart(BodyPartSlot.Head));
        Assert.Equal(Rows((ChestSlot, Chest)), Shown.Items);
        Assert.Equal(Tail, Assert.Single(Shown.Draw!.Parts).Item);
        Assert.Empty(Shown.Draw!.Regions);
        CharacterEditor.SetDraft(Now.WithoutPart(BodyPartSlot.Chest).WithPart(BodyPartSlot.Hands, LookItemRef.None).WithoutPlaces());
        Assert.Equal(0u, Assert.Single(Shown.Items).Item);   // hidden is something too
        CharacterEditor.SetDraft(Now.WithoutParts());
        Assert.True(Shown.IsGame);
        CharacterEditor.SetDraft(Now.WithPart(BodyPartSlot.Head, new(Head)));
        Close(applied, mode);
        Assert.True(Shown.IsGame);
    }

    [Theory]
    [InlineData(CharacterEditorNative.ModeCreator)]
    [InlineData(CharacterEditorNative.ModeBarber)]
    public void A_staged_part_waits_for_its_item_without_changing_the_draft(uint mode)
    {
        Open(mode);
        StandInItems.Add(Head);
        CharacterEditor.SetDraft(Now.WithPart(BodyPartSlot.Head, new(Head)));
        Assert.True(Shown.IsGame);
        Frame();
        StandInItems.Set([]);
        Frame();
        Assert.Equal(Rows((HeadSlot, Head)), Shown.Items);
        Assert.Equal([Ears], Shown.Draw!.Regions);
        StandInItems.Add(Head);
        Frame();
        Assert.True(Shown.IsGame);
        Assert.Equal(new LookItemRef(Head), Now.Part(BodyPartSlot.Head));
        Assert.Single(_host.DraftWrites);
    }

    [Fact]
    public void A_staged_missing_part_replaces_the_old_part_in_the_same_place()
    {
        const uint other = 0x71000007;
        PlacedPart("other", other, "tail");
        Wear(new PlacedDraw([new(Number("tail"), Tail, 0, 0, 0, 0)], []));
        Open();
        Assert.Equal(Tail, Assert.Single(Shown.Draw!.Parts).Item);
        StandInItems.Add(other);
        CharacterEditor.SetDraft(Now.WithPlace("m:tail", new PlacedPart(new(other))));
        Assert.True(Shown.IsGame);
        StandInItems.Set([]);
        Frame();
        Assert.Equal(other, Assert.Single(Shown.Draw!.Parts).Item);
        Assert.Single(_host.DraftWrites);
    }

    [Fact]
    public void A_staged_hairstyle_waits_for_its_item_without_changing_the_draft()
    {
        Open();
        StandInItems.Add(Braid);
        CharacterEditor.SetDraft(Now with { Hair = new LookItemRef(Braid) });
        Assert.Empty(_host.Previews);
        Frame();
        StandInItems.Set([]);
        Frame();
        Assert.Equal(Braid, Assert.Single(_host.Previews).Value.HairItem);
        StandInItems.Add(Braid);
        Frame();
        Assert.Empty(_host.Previews);
        Assert.Equal(new LookItemRef(Braid), Now.Hair);
        Assert.Single(_host.DraftWrites);
    }

    [Fact]
    public void The_barber_shows_what_the_character_wears_until_another_body_is_picked()
    {
        var draw = new PlacedDraw([new(Number("tail"), Tail, 0, 0, 0, 0)], [Ears, Coded]);
        Wear(draw, (HeadSlot, Head), ((uint)VisualSlot.Hair, Braid));
        Open();
        Assert.Equal(Rows(((uint)VisualSlot.Hair, Braid), (HeadSlot, Head)), Shown.Items);
        Assert.Equal(draw.Parts, Shown.Draw!.Parts);
        Assert.Equal(new HashSet<Guid> { Ears, Coded }, [.. Shown.Draw.Regions]);
        Frame();
        Assert.Single(_host.PreviewParts);
        var otherHair = CharacterCatalog.Presets.Select(p => p.Hair).First(h => CharacterCatalog.IsGameStyle(h) && h != Game.Hair);
        Pick(Game with { Hair = otherHair });
        Assert.Equal(Rows((HeadSlot, Head)), Shown.Items);
        Pick(Game with { Preset = Preset(1).Id });
        Assert.Equal(Rows(((uint)VisualSlot.Hair, Braid)), Shown.Items);
        Assert.Equal([Coded], Shown.Draw!.Regions);   // what code hides stays
        Assert.Empty(Shown.Draw.Parts);
        Pick(Game);
        Assert.Equal(2, Shown.Items.Length);
        Close(false);
        Assert.True(Shown.IsGame);
    }

    [Fact]
    public void A_draft_lies_over_what_the_character_wears_slot_by_slot()
    {
        Wear(new PlacedDraw([new(Number("tail"), Tail, 0, 0, 0, 0)], [Belly, Coded]), (HeadSlot, Head), (ChestSlot, OtherChest));
        Open();
        CharacterEditor.SetDraft(Now.WithPart(BodyPartSlot.Chest, new(Chest)).WithPlace("m:back", new PlacedPart(new(Fur))));
        Assert.Equal(Rows((HeadSlot, Head), (ChestSlot, Chest)), Shown.Items);
        Assert.Equal(new HashSet<uint> { Tail, Fur }, [.. Shown.Draw!.Parts.Select(p => p.Item)]);
        Assert.Equal(new HashSet<Guid> { Ears, Coded }, [.. Shown.Draw.Regions]);   // the old chest's region went with it
    }

    [Fact]
    public void The_figure_shows_what_Apply_would_give()
    {
        const uint raced = 0x71000010;
        ModLooks.Register(new ModPreset("m", "raced", raced, "Raced", null, Preset(0).Id, Game with { Preset = new(raced) },
            new Dictionary<BodyPartSlot, LookItemRef>(), null, null, LookUnlock.Always));
        LookOverlayValue[] helds = [new(), new() { Parts = new() { ["Head"] = Head, ["Chest"] = OtherChest }, Hair = Braid }];
        LookOverlayValue?[] layers = [null, new() { Parts = new() { ["Chest"] = Chest } }, new() { Preset = raced },
            new() { Preset = raced, Parts = new() { ["Head"] = Head } }, new() { Parts = new() { ["Hands"] = 0 } }];
        CharacterLook[] finals = [Game, Game with { Preset = Preset(1).Id }];
        foreach (var held in helds)
        foreach (var layer in layers)
        foreach (var final in finals)
        {
            var own = new Dictionary<uint, uint>();
            if (held.Hair != 0) own[(uint)VisualSlot.Hair] = held.Hair;
            for (var k = 0; k < VisualsNative.BodyPartSlotCount; k++)
                if (held.TryGetPart(VisualsNative.ExtraBodyPartSlots[k], out var item)) own[HeadSlot + (uint)k] = item;
            var got = CharacterEditorParts.After(new(own, null), new(null, layer, final, Game, false, false)).Items;
            var want = AppearanceRuntime.BarberDraftLook(held, Game, layer ?? new(), final);
            var parts = want.Parts.ToDictionary(p => HeadSlot + (uint)Array.IndexOf(VisualsNative.ExtraBodyPartSlots, p.Key), p => p.Value.Value);
            if (want.Hair.Value == Braid) parts[(uint)VisualSlot.Hair] = Braid;
            Assert.Equal(parts.OrderBy(p => p.Key), got.OrderBy(p => p.Key));
        }
    }

    [Fact]
    public void A_previewed_look_shows_its_parts_without_staging_and_the_last_mod_wins()
    {
        Open();
        CharacterEditor.SetDraft(Now.WithPart(BodyPartSlot.Head, new(Head)));
        CharacterEditor.SetPreview(Game.WithPart(BodyPartSlot.Chest, new(Chest)));
        Assert.Equal(Rows((ChestSlot, Chest)), Shown.Items);
        Assert.Equal(new LookItemRef(Head), Assert.Single(Now.Parts).Value);   // nothing staged
        _owner = 102;
        CharacterEditor.SetPreview(Game.WithPart(BodyPartSlot.Chest, new(OtherChest)));
        Assert.Equal(Rows((ChestSlot, OtherChest)), Shown.Items);
        CharacterEditorRuntime.OnOwnerUnloaded(102);
        Assert.Equal(Rows((ChestSlot, Chest)), Shown.Items);
        _owner = 101;
        CharacterEditor.ClearPreview();
        Assert.Equal(Rows((HeadSlot, Head)), Shown.Items);
    }

    [Fact]
    public void A_style_shown_on_its_own_is_not_covered_by_the_characters()
    {
        Wear(null, ((uint)VisualSlot.Hair, Braid), (HeadSlot, Head));
        Open();
        CharacterEditor.SetPreview(VisualOverride.Show(VisualSlot.Hair, new ItemId(Game.Hair.Value)));
        Assert.Equal(Rows((HeadSlot, Head)), Shown.Items);
        CharacterEditor.ClearPreview();
        Assert.Equal(2, Shown.Items.Length);
    }

    [Fact]
    public void The_own_pages_show_the_character_and_others_nobody()
    {
        Wear(null, (HeadSlot, Head));
        foreach (var hud in Enum.GetValues<HudScreen>())
        {
            Frame(hud);
            var own = hud is HudScreen.InGameMenu or HudScreen.Character or HudScreen.Backpack or HudScreen.ItemTinting;
            Assert.Equal(own ? new EntityId(10) : EntityId.None, Shown.Own);
            Assert.Empty(Shown.Items);
        }
        Assert.Equal(0, _host.WornReads);   // native reads it itself
        Frame(HudScreen.Character);
        _host.ClientWorldSession = 0;
        _host.LocalPlayer = EntityId.None;
        Frame(HudScreen.Character);
        Assert.True(Shown.IsGame);
    }

    [Fact]
    public void A_new_character_wears_nothing_of_the_last_one()
    {
        Wear(null, (HeadSlot, Head));
        Open(CharacterEditorNative.ModeCreator);
        Assert.Empty(_host.PreviewParts);
        Assert.Equal(0, _host.WornReads);
    }

    [Fact]
    public void Native_is_asked_again_until_the_last_part_is_off()
    {
        Open();
        CharacterEditor.SetDraft(Now.WithPart(BodyPartSlot.Head, new(Head)));
        _host.PartsLeft = true;
        Close(false);
        Frame();
        Frame();
        Assert.True(_host.PreviewParts.Count >= 4 && Shown.IsGame);
        _host.PartsLeft = false;
        Frame();
        var said = _host.PreviewParts.Count;
        Frame();
        Assert.Equal(said, _host.PreviewParts.Count);
    }

    [Fact]
    public void A_reloaded_mod_and_a_changed_character_are_looked_at_again()
    {
        Open();
        CharacterEditor.SetDraft(Now.WithPlace("m:tail", new PlacedPart(new(Tail))));
        Assert.Single(Shown.Draw!.Parts);
        BodyPlaceCatalog.Forget("m");
        Frame();
        Assert.True(Shown.IsGame);
        Wear(null, (HeadSlot, Head));
        Frame();
        Assert.Equal(Rows((HeadSlot, Head)), Shown.Items);
        _host.Worn = WornParts.None;
        CharacterEditorParts.WornMayHaveChanged(any: false);
        Frame();
        Assert.True(Shown.IsGame);
    }

    [Fact]
    public void A_colour_only_preview_keeps_the_worn_hairstyle()
    {
        Wear(null, ((uint)VisualSlot.Hair, Braid));
        Open();
        CharacterEditor.SetPreview(VisualOverride.HairColor(VisualSlot.Hair, CharacterCatalog.HairColors[0].Id));
        Assert.Equal(Rows(((uint)VisualSlot.Hair, Braid)), Shown.Items);
    }

    [Fact]
    public void A_new_world_does_not_inherit_the_barbers_preview()
    {
        Open();
        CharacterEditor.SetPreview(Game.WithPart(BodyPartSlot.Head, new(Head)));
        ++_host.ClientWorldSession;  // player number reused, still no close event
        Frame();
        Assert.True(Shown.IsGame);
    }

    [Fact]
    public void The_old_preview_never_moves_to_a_new_creators_slot()
    {
        _host.Slot = 2;
        Open(CharacterEditorNative.ModeCreator);
        CharacterEditor.SetPreview(Game.WithPart(BodyPartSlot.Head, new(Head)));
        _host.Slot = 3;
        Frame(); // native already changed slot, the UI hasn't seen the new OPENED yet
        Assert.True(Shown.IsGame);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_clear_from_the_last_screen_leaves_the_new_preview_alone(bool useNull)
    {
        Open();
        CharacterEditorRuntime.CallerOwnerOverride = () =>
        {
            CharacterEditorRuntime.CallerOwnerOverride = () => _owner;
            Close(false);
            Open();
            CharacterEditor.SetPreview(Game.WithPart(BodyPartSlot.Head, new(Head)));
            return _owner;
        };
        if (useNull) CharacterEditor.SetPreview((CharacterLook?)null);
        else CharacterEditor.ClearPreview();
        Assert.Equal(Rows((HeadSlot, Head)), Shown.Items);
        Assert.Single(_host.Previews);
    }

    [Fact]
    public void Reload_removes_the_mods_preview_and_keeps_the_players_draft()
    {
        Open(CharacterEditorNative.ModeCreator);
        CharacterEditor.SetDraft(Game.WithPart(BodyPartSlot.Head, new(Head)));
        CharacterEditorRuntime.OnOwnerUnloaded(102);
        Assert.Equal(Rows((HeadSlot, Head)), Shown.Items);
        CharacterEditor.SetPreview(Game.WithPart(BodyPartSlot.Chest, new(Chest)));
        Assert.Equal(Rows((ChestSlot, Chest)), Shown.Items);
        CharacterEditorRuntime.OnOwnerUnloaded(_owner);
        Assert.Equal(Rows((HeadSlot, Head)), Shown.Items);
        Assert.Equal(new LookItemRef(Head), Assert.Single(Now.Parts).Value);
    }

    [Fact]
    public void The_only_placed_draft_returns_when_its_definition_loads_again()
    {
        Open();
        CharacterEditor.SetDraft(Game.WithPlace("m:tail", new PlacedPart(new(Tail))));
        Frame();
        BodyPlaceCatalog.Forget("m");
        Frame();
        Assert.True(Shown.IsGame);
        Assert.True(BodyPlaceCatalog.TryRegister(new ModPlace("m", "tail", "m:tail", "tail", null, LookUnlock.Always), out _));
        PlacedPart("fox", Tail, "tail");
        Frame();
        Assert.Equal(Tail, Assert.Single(Shown.Draw!.Parts).Item);
    }

    [Fact]
    public void A_failed_link_is_drained_on_an_unchanged_screen()
    {
        Open();
        CharacterEditor.SetPreview(Game.WithPart(BodyPartSlot.Head, new(Head)));
        Frame();
        _host.PartsLeft = true;
        _host.PreviewPartsAvailable = false;
        Frame();
        Assert.True(Shown.IsGame);
        var sent = _host.PreviewParts.Count;
        _host.PartsLeft = false;
        Frame();
        Frame();
        Assert.Equal(sent + 1, _host.PreviewParts.Count);
    }

    [Fact]
    public void Where_native_cannot_do_it_nothing_is_said()
    {
        _host.PreviewPartsAvailable = false;
        Wear(null, (HeadSlot, Head));
        Open();
        CharacterEditor.SetDraft(Now.WithPart(BodyPartSlot.Head, new(Head)));
        Assert.False(CharacterEditor.PreviewPartsAvailable);
        Assert.Empty(_host.PreviewParts);
        Assert.Equal(new LookItemRef(Head), Assert.Single(Now.Parts).Value);
    }
}
