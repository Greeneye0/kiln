// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln.BlockTests;

public sealed class WornVfxTests
{
    private static readonly EntityId Self = new(1), Other = new(2);

    private sealed class Viewer : IWornViewer, IDisposable
    {
        private readonly IWornViewer _real = WornVfx.Viewer;
        public bool IsClient { get; set; } = true;
        public uint Session { get; set; } = 1;
        internal Action<ulong>? Tick;
        internal Action? Clear;
        internal int Watches, Reads;
        internal readonly Dictionary<(EntityId, CosmeticSlot), uint> Visible = [];
        internal readonly List<(Guid Effect, EntityId Who, Slot Slot, Offset Offset, VfxParams? Parameters)> Plays = [];
        internal readonly Dictionary<VfxHandle, VfxEndReason> Ended = [];
        internal readonly List<uint> Stops = [];
        private readonly HashSet<ModBlocks> _mods = [];

        internal Viewer() => WornVfx.Viewer = this;
        public IDisposable Watch(Action<ulong> tick, Action clear)
        {
            Watches++;
            Tick = tick;
            Clear = clear;
            return new Subscription(this);
        }
        private sealed class Subscription(Viewer viewer) : IDisposable
        {
            public void Dispose() { viewer.Tick = null; viewer.Clear = null; }
        }
        public void Read(ulong owner, ulong step, Dictionary<(EntityId, CosmeticSlot), uint> visible)
        {
            Reads++;
            foreach (var (key, item) in Visible) visible.Add(key, item);
        }
        public VfxHandle Play(Guid effect, EntityId wearer, Slot slot, Offset offset, VfxParams? parameters)
        {
            Plays.Add((effect, wearer, slot, offset, parameters));
            return new((uint)Plays.Count);
        }
        public VfxEndReason End(VfxHandle handle) => Ended.GetValueOrDefault(handle);
        public void Stop(VfxHandle handle) => Stops.Add(handle.Value);
        public void Dispose()
        {
            foreach (var mod in _mods) WornVfx.Forget(mod);
            WornVfx.Viewer = _real;
        }
        internal uint Commit<T>(ModBlocks mod, string name, T block) where T : class, IBlock
        {
            _mods.Add(mod);
            var (handle, low, _) = Compiler.Lower(mod, name, block);
            low.RunAfterCommitForTests();
            return handle.Id;
        }
    }

    private static CosmeticBlock Piece(CosmeticSlot place, VfxRef? vfx) => new()
    {
        Name = "Piece", Slot = place, Look = new WornLook { Like = "Vanity_TX_Hunter_Helmet", Vfx = vfx },
    };

    private static ModBlocks Mod(string id = "wardrobe")
    {
        var mod = new ModBlocks(id, 1) { ReadyHooked = true, ManifestClients = "mod" };
        var glow = new VfxBlock { Particles = [new ParticleBlock { Rate = 4, Lifetime = 1 }] };
        mod.Handles["glow"] = Compiler.Lower(mod, "glow", glow).Handle;
        return mod;
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(8u)]
    [InlineData(16u)]
    [InlineData(27u)]
    public void A_joined_client_tries_every_loaded_player_once_and_its_own_first(uint local)
    {
        var others = Enumerable.Range(1, 16).Select(id => new ClientPlayer(new EntityId((uint)id), "", true, null)).ToArray();
        var ids = WornViewer.JoinedPlayers(new EntityId(local), others, stackalloc EntityId[17]).ToArray();
        Assert.Equal(local > 16 ? 17 : 16, ids.Length);
        if (local != 0) Assert.Equal(new EntityId(local), ids[0]);
        for (uint id = 1; id <= 16; id++) Assert.Single(ids, who => who.Value == id);

        ClientPlayer[] far = [new(new EntityId(92), "", false, null), new(new EntityId(85), "", true, null)];
        Assert.Equal(new EntityId(85), WornViewer.JoinedPlayers(new EntityId(local), far, stackalloc EntityId[3])[^1]);
        Assert.DoesNotContain(new EntityId(92), WornViewer.JoinedPlayers(new EntityId(local), far, stackalloc EntityId[3]).ToArray());
    }

    [Fact]
    public void Sixteen_wearers_share_one_watch_and_steady_effects_do_not_allocate_or_double()
    {
        using var viewer = new Viewer();
        var mod = Mod();
        var players = Enumerable.Range(1, 16).Select(id => new EntityId((uint)id)).ToArray();
        foreach (var place in Enum.GetValues<CosmeticSlot>().Where(p => p != CosmeticSlot.Glider))   // a glider's effect is on its wing (GliderWingTests)
        {
            var item = viewer.Commit(mod, $"piece{(int)place}", Piece(place, "glow"));
            foreach (var wearer in players)
                viewer.Visible[(wearer, place)] = item;
        }
        Assert.Equal(1, viewer.Watches);
        viewer.Tick!(1);
        viewer.Tick(7);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (ulong i = 0; i < 100; i++) viewer.Tick(13 + 6 * i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(102, viewer.Reads);
        // Head, chest, both hands, knees and feet, plus a separate chest effect for the cloak.
        Assert.Equal(16 * 9, viewer.Plays.Count);
        foreach (var wearer in players)
            Assert.Equal(2, viewer.Plays.Count(p => p.Who == wearer && p.Slot == Slot.Chest));
        Assert.Empty(viewer.Stops);
        Assert.Equal(0, allocated);
        WornVfx.Forget(mod);
        Assert.Equal(16 * 9, viewer.Stops.Distinct().Count());
        Assert.Null(viewer.Tick);
    }

    [Fact]
    public void An_unused_look_and_a_plain_item_need_no_viewer()
    {
        using var viewer = new Viewer();
        var mod = Mod();
        var plain = Compiler.Lower(mod, "hat", new CosmeticBlock
        {
            Name = "Hat", Slot = CosmeticSlot.Head, Look = new WornLook { Like = "Armor_T0_Fur_Helmet" },
        }).Low;
        Assert.Null(plain.Json["worn"]!["vfx"]);
        var unused = Compiler.Lower(mod, "unused", BlockJson.Parse<WornLook>("""{"like":"Armor_T0_Fur_Helmet","vfx":"glow"}""")).Low;
        Assert.Null(unused.Json["items"]);
        Assert.Equal("glow", (string?)unused.Json["vfx"]!["name"]);
        plain.RunAfterCommitForTests();
        unused.RunAfterCommitForTests();
        Assert.Equal(0, viewer.Watches);
        viewer.IsClient = false;
        viewer.Commit(mod, "helm", Piece(CosmeticSlot.Head, "glow"));
        Assert.Equal(0, viewer.Watches);
    }

    [Fact]
    public void A_set_piece_with_just_like_and_vfx_wears_the_effect_without_creating_a_held_entity()
    {
        var mod = Mod();
        var piece = BlockJson.Parse<ArmorBlock>("""
            {"name":"Gloves","slot":"arms","set":{"arms":{"like":"Armor_T0_Fur_Arms","vfx":"glow"}}}
            """);
        var low = Compiler.Lower(mod, "mitts", piece).Low;
        Assert.Null(low.Json["templates"]);
        Assert.Equal("glow", low.Json["worn"]!["vfx"]!["name"]!.GetValue<string>());
        Assert.Equal("Armor_T0_Fur_Arms", low.Json["worn"]!["like"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("missing", "look.vfx")]
    [InlineData("""{"name":"glow","size":-1}""", "look.vfx.size")]
    [InlineData("""{"name":"glow","parameters":{"bogus":1}}""", "look.vfx.parameters.bogus")]
    public void A_bad_reference_names_the_worn_field(string effect, string field)
    {
        var json = new JsonObject { ["name"] = "Boots", ["slot"] = "feet", ["look"] = new JsonObject
        {
            ["like"] = "Armor_T0_Fur_Boots", ["vfx"] = effect.StartsWith('{') ? JsonNode.Parse(effect) : effect,
        }};
        var block = BlockJson.Parse<CosmeticBlock>(json.ToJsonString());
        Assert.Equal(field, Assert.Throws<BlockError>(() => Compiler.Lower(Mod(), "boots", block)).Field);
    }

    [Fact]
    public void Only_a_mod_effect_on_a_game_look_needs_the_mod_on_every_client()
    {
        var mod = Mod();
        mod.ManifestClients = "kiln";
        var game = Piece(CosmeticSlot.Head, "game:0043def4-4a46-4df3-9c35-ded487281eb6");
        var lowered = Compiler.Lower(mod, "lantern", game);
        Assert.Equal(game, Assert.IsType<BlockHandle<CosmeticBlock>>(lowered.Handle).Block);
        var error = Assert.Throws<BlockError>(() => Compiler.Lower(mod, "helm", Piece(CosmeticSlot.Head, "glow")));
        Assert.Equal("look.vfx", error.Field);
        Assert.Contains("clients", error.Message);
    }

    [Fact]
    public void A_staged_look_waits_for_promotion_and_revocation_disarms_it_even_between_worlds()
    {
        using var viewer = new Viewer();
        var plan = Mod();
        plan.StagesFor = Mod();
        viewer.Visible[(Self, CosmeticSlot.Head)] = viewer.Commit(plan, "helm", Piece(CosmeticSlot.Head, "glow"));
        viewer.Tick!(1);
        Assert.Empty(viewer.Plays);
        plan.Promoted = true;
        viewer.Tick(2);
        Assert.Single(viewer.Plays);
        viewer.Session = 0;
        viewer.Tick(3);
        Assert.Equal([1u], viewer.Stops);
        Assert.Equal(2, viewer.Reads);
        plan.Revoked = true;
        viewer.Tick(4);
        Assert.Null(viewer.Tick);
    }

    [Fact]
    public void Default_attachments_follow_the_wearer_even_without_a_held_item()
    {
        using var viewer = new Viewer();
        var mod = Mod();
        foreach (var place in Enum.GetValues<CosmeticSlot>().Where(p => p != CosmeticSlot.Glider))   // a glider's effect is on its wing (GliderWingTests)
            viewer.Visible[(Other, place)] = viewer.Commit(mod, $"gear_{(int)place}", Piece(place, "glow"));
        Assert.Equal(1, viewer.Watches);
        viewer.Tick!(1);
        viewer.Tick(2);
        Assert.Equal([Slot.Head, Slot.Chest, Slot.HandL, Slot.HandR, Slot.KneeL, Slot.KneeR, Slot.FootL, Slot.FootR, Slot.Chest],
            viewer.Plays.Select(p => p.Slot));
        Assert.All(viewer.Plays, p => Assert.Equal(Other, p.Who));
        viewer.Visible.Clear();
        viewer.Tick(3);
        Assert.Equal(9, viewer.Stops.Distinct().Count());
    }

    [Fact]
    public void An_explicit_slot_on_a_model_replaces_the_pair_and_keeps_the_named_look_and_its_settings()
    {
        using var viewer = new Viewer();
        var mod = Mod();
        var look = BlockJson.Parse<WornLook>("""
            {"model":"66dd6173-641d-4d29-83ec-f65a7c719830","vfx":{"name":"glow","slot":"leftHand",
             "offset":[0,0.25,0],"tint":"#4080ff","size":2,"parameters":{"speed":3.5}}}
            """);
        mod.Handles["shine"] = Compiler.Lower(mod, "shine", look).Handle;
        var armor = BlockJson.Parse<ArmorBlock>("""{"name":"Gloves","slot":"arms","look":"shine"}""");
        var worn = Compiler.Lower(mod, "gloves", armor).Low.Json["worn"]!;
        Assert.Equal(3.5, (double)worn["vfx"]!["parameters"]!["speed"]!);
        Assert.Equal("HandL", (string?)worn["vfxSlots"]![0]);
        viewer.Visible[(Self, CosmeticSlot.Arms)] = viewer.Commit(mod, "gloves", armor);
        viewer.Tick!(1);
        var play = Assert.Single(viewer.Plays);
        Assert.Equal(Slot.HandL, play.Slot);
        Assert.Equal(.25f, play.Offset.Local.Y);
        Assert.True(play.Parameters!.TryGet("speed", out float speed));
        Assert.Equal(3.5f, speed);
        Assert.True(play.Parameters.TryGet("size", out float size));
        Assert.Equal(2, size);
        Assert.True(play.Parameters.TryGet("color", out Color color));
        Assert.Equal(new Color(0x40, 0x80, 0xff), color);
    }

    [Fact]
    public void A_late_game_template_keeps_its_starting_values_under_the_override()
    {
        using var viewer = new Viewer();
        var mod = Mod();
        var lamp = new VfxRef("game:lamp") { Parameters = new Dictionary<string, VfxValue> { ["light_radius"] = 5f } };
        viewer.Visible[(Other, CosmeticSlot.Head)] = viewer.Commit(mod, "lamp", Piece(CosmeticSlot.Head, lamp));
        Assert.Null(viewer.Tick);
        var id = Guid.Parse("0043def4-4a46-4df3-9c35-ded487281eb6");
        var words = Vfx.Layout(VfxId.Of(id))!.Block(new VfxParams().Set("light_intensity", 2f));
        Assert.Single(mod.VfxLates).Fill(new VfxResolved(id, words, null));
        viewer.Tick!(1);
        var play = Assert.Single(viewer.Plays);
        Assert.Equal(id, play.Effect);
        Assert.True(play.Parameters!.TryGet("light_radius", out float radius));
        Assert.Equal(5, radius);
        Assert.True(play.Parameters.TryGet("light_intensity", out float intensity));
        Assert.Equal(2, intensity);
    }

    [Fact]
    public void Visibility_respects_the_outer_piece_the_two_masks_and_overrides()
    {
        var place = CosmeticSlot.Arms;
        uint Item(PlayerGearSlots shown = PlayerGearSlots.All, uint hidden = 0, uint vanity = 2, uint armor = 1,
            VisualOverride? change = null) => WornViewer.Visible(place, shown, hidden, vanity, armor, 0, change);
        Assert.Equal(2u, Item());
        Assert.Equal(1u, Item(vanity: 0));
        Assert.Equal(0u, Item(armor: 0, vanity: 0));
        Assert.Equal(0u, Item(PlayerGearSlots.All & ~PlayerGearSlots.Gloves));
        Assert.Equal(0u, Item(hidden: 1u << (int)BodyPart.ArmorArms));
        Assert.Equal(2u, Item(hidden: 1u << (int)BodyPart.ArmorHead));
        Assert.Equal(0u, Item(change: VisualOverride.Hide(VisualSlot.Arms)));
        Assert.Equal(3u, Item(change: VisualOverride.Show(VisualSlot.Arms, new ItemId(3))));
    }

    [Fact]
    public void A_replicated_visual_needs_no_visual_entity_but_cannot_override_an_empty_slot()
    {
        var layout = new WornViewer.Layout(256, 4, 8, 8);
        var bytes = new byte[layout.Size];
        var place = CosmeticSlot.Feet;
        BitConverter.TryWriteBytes(bytes.AsSpan(8 + 8 * (int)BodyPart.ArmorFeet), 42u);
        uint Item(uint? armor) => WornViewer.Visible(place, PlayerGearSlots.Feet, layout.Hidden(bytes),
            0, armor, layout.Visual(bytes, place), null);
        Assert.Equal(42u, Item(null));
        Assert.Equal(0u, Item(0));
        Assert.Equal(77u, Item(77));
        BitConverter.TryWriteBytes(bytes.AsSpan(4), 1u << (int)BodyPart.ArmorFeet);
        Assert.Equal(0u, Item(null));
        Assert.Equal(0u, Item(77));
        Assert.Equal(0u, layout.Visual(bytes.AsSpan(0, 8), place));
    }

    [Fact]
    public void A_reset_retires_a_pending_name_and_the_same_item_can_be_registered_again()
    {
        using var viewer = new Viewer();
        var mod = Mod();
        var lamp = Piece(CosmeticSlot.Head, "game:lamp");
        viewer.Visible[(Self, CosmeticSlot.Head)] = viewer.Commit(mod, "hat", lamp);
        var late = Assert.Single(mod.VfxLates);
        mod.Reset();
        late.Fill(new VfxResolved(Guid.NewGuid(), null, null));
        Assert.Null(viewer.Tick);
        mod.ReadyHooked = true;
        viewer.Commit(mod, "hat", lamp);
        var second = Guid.NewGuid();
        Assert.Single(mod.VfxLates).Fill(new VfxResolved(second, null, null));
        viewer.Tick!(1);
        Assert.Equal(second, Assert.Single(viewer.Plays).Effect);
        mod.Reset();
        Assert.Equal([1u], viewer.Stops);
        Assert.Null(viewer.Tick);
    }

    [Fact]
    public void A_shared_sets_inline_glow_belongs_to_its_author_and_returns_after_a_provider_reload()
    {
        using var viewer = new Viewer();
        var provider = AffixBlockFace.TheBlocks.ModFor("worn-lights", () => 2);
        var owner = Mod(provider.Id);
        var glow = owner.Handles["glow"];
        try
        {
            provider.Handles["glow"] = glow;
            var shared = BlockJson.Parse<ArmorSet>("""{"arms":{"like":"Vanity_TX_noble_Gloves","vfx":"glow"}}""");
            provider.Handles["shared"] = Compiler.Lower(owner, "shared", shared).Handle;
            var gloves = BlockJson.Parse<ArmorBlock>("""{"name":"Gloves","slot":"arms","set":"worn-lights:shared"}""");
            viewer.Visible[(Self, CosmeticSlot.Arms)] = viewer.Commit(Mod(), "gloves", gloves);
            viewer.Tick!(1);
            Assert.Equal(2, viewer.Plays.Count);
            Assert.All(viewer.Plays, play => Assert.Equal(glow.Guid, play.Effect));
            provider.Reset();
            Assert.Equal([1u, 2u], viewer.Stops.Order());
            viewer.Tick(2);
            Assert.Equal(2, viewer.Plays.Count);
            provider.Handles["glow"] = glow;
            viewer.Tick(3);
            viewer.Tick(4);
            Assert.Equal(4, viewer.Plays.Count);
        }
        finally { provider.Reset(); }
    }

    [Fact]
    public void A_shared_sets_named_look_gets_its_glow_and_gradient_from_the_set_author()
    {
        using var viewer = new Viewer();
        var provider = AffixBlockFace.TheBlocks.ModFor("set-author", () => 2);
        var author = Mod(provider.Id);
        try
        {
            var look = BlockJson.Parse<WornLook>("""{"like":"Armor_T0_Fur_Helmet","materials":{"*":"strand"},"vfx":"glow"}""");
            provider.Handles["glow"] = author.Handles["glow"];
            provider.Handles["strand"] = Compiler.Lower(author, "strand", new MaterialBlock { Gradient = true }).Handle;
            provider.Handles["cap"] = Compiler.Lower(author, "cap", look).Handle;
            provider.Handles["shared"] = Compiler.Lower(author, "shared", new ArmorSet { Head = "cap" }).Handle;
            var mod = Mod();
            var hat = BlockJson.Parse<ArmorBlock>("""{"name":"Hat","slot":"head","set":"set-author:shared"}""");
            viewer.Visible[(Self, CosmeticSlot.Head)] = viewer.Commit(mod, "hat", hat);
            viewer.Tick!(1);
            Assert.Equal(provider.Handles["glow"].Guid, Assert.Single(viewer.Plays).Effect);
            Assert.Contains(mod.Warnings, w => w.Contains("set.head.materials") && w.Contains("gradient"));
        }
        finally { provider.Reset(); }
    }

    [Fact]
    public void A_reloaded_copy_must_still_be_a_vfx_with_the_original_layout()
    {
        using var viewer = new Viewer();
        var provider = AffixBlockFace.TheBlocks.ModFor("worn-copy", () => 2);
        var id = Guid.NewGuid();
        var original = Guid.Parse("0043def4-4a46-4df3-9c35-ded487281eb6");
        var glow = new VfxRef("worn-copy:lamp") { Parameters = new() { ["light_radius"] = 5f } };
        try
        {
            provider.ResourceCopies["lamp"] = (id, original, ResourceCopies.VfxType);
            viewer.Visible[(Self, CosmeticSlot.Head)] = viewer.Commit(Mod(), "hat", Piece(CosmeticSlot.Head, glow));
            viewer.Tick!(1);
            Assert.Single(viewer.Plays);
            provider.Reset();
            Assert.Equal([1u], viewer.Stops);
            provider.ResourceCopies["lamp"] = (id, original, "keen::RenderModel");
            viewer.Tick(2);
            Assert.Single(viewer.Plays);
            provider.ResourceCopies["lamp"] = (id, Guid.NewGuid(), ResourceCopies.VfxType);
            viewer.Tick(3);
            Assert.Single(viewer.Plays);
            provider.ResourceCopies["lamp"] = (id, original, ResourceCopies.VfxType);
            viewer.Tick(4);
            Assert.Equal(2, viewer.Plays.Count);
        }
        finally { provider.Reset(); }
    }

    [Fact]
    public void Two_mods_a_late_arrival_vanity_range_and_session_changes_have_independent_lifetimes()
    {
        using var viewer = new Viewer();
        var a = Mod("first");
        var b = Mod("second");
        var head = viewer.Commit(a, "head", Piece(CosmeticSlot.Head, "glow"));
        var vanity = viewer.Commit(b, "hat", Piece(CosmeticSlot.Head, "glow"));
        var chest = viewer.Commit(b, "chest", Piece(CosmeticSlot.UpperBody, new VfxRef("glow") { Slot = VfxSlot.Head }));
        viewer.Visible[(Self, CosmeticSlot.Head)] = head;
        viewer.Visible[(Self, CosmeticSlot.UpperBody)] = chest;
        viewer.Tick!(1);
        Assert.Equal(2, viewer.Plays.Count);
        viewer.Visible[(Other, CosmeticSlot.Head)] = head;
        viewer.Tick(2);
        Assert.Equal(Other, viewer.Plays[2].Who);
        viewer.Visible[(Self, CosmeticSlot.Head)] = vanity;
        viewer.Tick(3);
        Assert.Equal([1u], viewer.Stops);
        Assert.NotEqual(viewer.Plays[0].Effect, viewer.Plays[3].Effect);
        viewer.Visible[(Self, CosmeticSlot.Head)] = 99; // ordinary vanity
        viewer.Visible.Remove((Other, CosmeticSlot.Head));
        viewer.Tick(4);
        Assert.Equal([1u, 3u, 4u], viewer.Stops.Order());
        viewer.Visible[(Other, CosmeticSlot.Head)] = head;
        viewer.Tick(5);
        Assert.Equal(5, viewer.Plays.Count);
        WornVfx.Forget(a);
        Assert.Equal(5u, viewer.Stops.Last());
        viewer.Session++;
        viewer.Tick(6);
        Assert.Equal(2u, viewer.Stops.Last());
        Assert.Equal(6, viewer.Plays.Count);
        viewer.Clear!();
        Assert.Equal(6u, viewer.Stops.Last());
        WornVfx.Forget(b);
        Assert.Null(viewer.Tick);
        Assert.Equal(6, viewer.Stops.Distinct().Count());
    }

    [Theory]
    [InlineData(2u, 10ul)]  // new client body
    [InlineData(1u, 20ul)]  // the host saw a new join before the next scan
    public void A_reused_player_id_inherits_neither_a_live_attachment_nor_a_finished_one_shot(uint generation, ulong joined)
    {
        using var viewer = new Viewer();
        using var bodies = new WornViewer();
        var mod = Mod();
        var gloves = viewer.Commit(mod, "gloves", Piece(CosmeticSlot.Arms, "glow"));
        viewer.Visible[(Self, CosmeticSlot.Arms)] = gloves;
        viewer.Visible[(Other, CosmeticSlot.Arms)] = gloves;
        bodies.Observe(Other, 1, 10);
        viewer.Tick!(1);
        viewer.Ended[new(3)] = VfxEndReason.Finished;
        viewer.Tick(7);
        bodies.Observe(Other, 1, 10);
        viewer.Tick(13);
        Assert.Equal(4, viewer.Plays.Count);
        Assert.Empty(viewer.Stops);
        bodies.Observe(Other, generation, joined);
        viewer.Tick(19);
        Assert.Equal([4u], viewer.Stops);
        Assert.Equal(6, viewer.Plays.Count);
        Assert.All(viewer.Plays.Skip(4), play => Assert.Equal(Other, play.Who));
    }

    [Fact]
    public void Lost_entities_recover_but_one_shots_and_missing_bones_do_not_repeat()
    {
        using var viewer = new Viewer();
        var mod = Mod();
        var key = (Other, CosmeticSlot.Head);
        var hat = viewer.Visible[key] = viewer.Commit(mod, "hat", Piece(key.Item2, "glow"));
        viewer.Tick!(1);
        viewer.Ended[new(1)] = VfxEndReason.EntityGone;
        viewer.Tick(2);
        viewer.Ended[new(2)] = VfxEndReason.Finished;
        viewer.Tick(3);
        viewer.Tick(4);
        Assert.Equal(2, viewer.Plays.Count);
        for (var i = 3; i <= 4; i++)
        {
            viewer.Visible.Clear();
            viewer.Tick(5);
            viewer.Visible[key] = hat;
            viewer.Tick(6);
            viewer.Ended[new((uint)i)] = VfxEndReason.NoInstance;
            viewer.Tick(7);
            viewer.Tick(8);
            Assert.Equal(i, viewer.Plays.Count);
        }
        Assert.Single(mod.Warnings, w => w.Contains("no effect appeared at Head"));
    }
}
