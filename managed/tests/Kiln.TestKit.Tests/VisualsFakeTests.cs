// SPDX-License-Identifier: MIT
// Offline TestKit integration tests for Kiln.Visuals and KilnHarness.Visuals (Fakes/Visuals/).
using Xunit;

namespace Kiln.TestKit.Tests;

public sealed class VisualsFakeModA : Mod;

public sealed class VisualsFakeModB : Mod;

public sealed unsafe class VisualsFakeTests
{
    private static VisualsNative.Table* T => (VisualsNative.Table*)KitBackend.Instance.Service(VisualsNative.Service, 1);

    [Fact]
    public void The_same_local_player_keeps_a_try_on_through_travel_and_respawn_but_not_a_track_gap()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var me = new EntityId(31);
        kiln.Visuals.SetLocalPlayer(me);
        var saved = BodyPlacesClient.Write;
        PlacedDraw? last = null;
        try
        {
            BodyPlacesClient.Write = (_, draw) => last = draw;
            Assert.True(BodyPlacesClient.TryOn(me.Value, 7, new PlacedRow(7, 101, 0, 0, 0, 0)));
            VisualsRuntime.PumpLocalVisuals(_ => (ReadStatus.Ok, 10));
            VisualsRuntime.PumpLocalVisuals(_ => (ReadStatus.Absent, 0));
            Assert.NotNull(last);
            VisualsRuntime.MarkVisualBoundary(2, me.Value);
            VisualsRuntime.MarkVisualBoundary(1, me.Value);
            VisualsRuntime.PumpLocalVisuals(_ => (ReadStatus.Ok, 11));
            Assert.NotNull(last);
            VisualsRuntime.MarkVisualBoundary(5, 0);
            VisualsRuntime.PumpLocalVisuals();
            Assert.Null(last);
        }
        finally
        {
            BodyPlacesClient.Reset();
            BodyPlacesClient.Write = saved;
        }
    }

    [Fact]
    public void A_respawn_with_a_new_id_ends_the_old_characters_try_on()
    {
        using var kiln = new KilnHarness();
        kiln.Boot();
        var before = new EntityId(31);
        kiln.Visuals.SetLocalPlayer(before);
        var table = new Dictionary<uint, PlacedDraw?>();
        var saved = BodyPlacesClient.Write;
        try
        {
            BodyPlacesClient.Write = (entity, draw) => table[entity] = draw;
            Assert.True(BodyPlacesClient.TryOn(before.Value, 7, new PlacedRow(7, 101, 0, 0, 0, 0)));
            VisualsRuntime.ClientPump();
            Assert.Equal(101u, Assert.Single(table[before.Value]!.Parts).Item);
            kiln.Visuals.SetLocalPlayer(new EntityId(32));
            VisualsRuntime.ClientPump();
            Assert.Null(table[before.Value]);
            Assert.False(table.ContainsKey(32));
        }
        finally
        {
            BodyPlacesClient.Reset();
            BodyPlacesClient.Write = saved;
        }
    }

    [Fact]
    public void Table_matches_v2_abi_and_coverage_reports_recording_fake()
    {
        Assert.Equal(32, sizeof(VisualsNative.OverrideEntry));
        Assert.Equal(148, sizeof(VisualsNative.StatusData));
        Assert.Equal(64, sizeof(VisualsNative.Table));
        Assert.Equal(88, sizeof(VisualsNative.TableV2));
        Assert.True(T != null);
        Assert.Equal((uint)sizeof(VisualsNative.TableCreatures), ((uint*)T)[0]);
        Assert.Equal(2u, ((uint*)T)[1]);
#pragma warning disable KILNX037 // experimental body-parts capability
        Assert.Contains(Coverage.All, r => r.Area == "Visuals" &&
            r.Kind == CoverageKind.RecordingFake &&
            r.Capabilities.Contains(VisualsNative.Service) &&
            r.Capabilities.Contains(Visuals.EquipmentCapability) &&
            r.Capabilities.Contains(Visuals.GliderCapability) &&
            r.Capabilities.Contains(Visuals.ColorsCapability) &&
            r.Capabilities.Contains(Visuals.BodyPartsCapability));
#pragma warning restore KILNX037
    }

    [Fact]
    public void Colours_compose_offline_and_need_the_colours_capability()
    {
        using var kiln = new KilnHarness();
        var modA = kiln.Load<VisualsFakeModA>(new ModManifest("vis-col-a"));
        var modB = kiln.Load<VisualsFakeModB>(new ModManifest("vis-col-b"));
        kiln.Boot();
        var player = kiln.Players.Join("Tester");
        kiln.Step();
        Assert.True(Visuals.ColorsAvailable);

        var teal = new VisualColors(new Color(0x10, 0x80, 0x90), new Color(0x20, 0x30, 0x40), new Color(0xff, 0xee, 0xdd));
        var gold = VisualColors.All(new Color(0xd4, 0xaf, 0x37));

        kiln.As(modA, () => Visuals.Set(player.Entity, VisualOverride.Recolor(VisualSlot.UpperBody, teal)));
        var eff = kiln.Visuals.Effective(player.Entity, VisualSlot.UpperBody)!.Value;
        Assert.Null(eff.Item);
        Assert.False(eff.Hidden);
        Assert.Equal(teal, eff.Colors);
        Assert.Equal(teal, Visuals.Effective(player.Entity, VisualSlot.UpperBody)!.Value.Colors);
        Assert.Equal(teal, kiln.Visuals.Calls[^1].Override!.Value.Colors);

        // A higher-priority swap with its own colours wins; clearing it brings the recolour back.
        kiln.As(modB, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.UpperBody, new ItemId(42), priority: 5) with { Colors = gold }));
        eff = Visuals.Effective(player.Entity, VisualSlot.UpperBody)!.Value;
        Assert.Equal(new ItemId(42), eff.Item);
        Assert.Equal(gold, eff.Colors);
        kiln.As(modB, () => Visuals.Clear(player.Entity, VisualSlot.UpperBody));
        Assert.Equal(teal, kiln.Visuals.EffectiveOf(player.Entity)[VisualSlot.UpperBody].Colors);

        // Local try-on with colours wins on this client.
        kiln.Visuals.SetLocalPlayer(player.Entity);
        kiln.As(modB, () => Visuals.SetLocalPreview(VisualOverride.Recolor(VisualSlot.UpperBody, gold)));
        Assert.Equal(gold, Visuals.Effective(player.Entity, VisualSlot.UpperBody)!.Value.Colors);
        kiln.As(modB, () => Visuals.ClearAllLocalPreview());
        Assert.Equal(teal, Visuals.Effective(player.Entity, VisualSlot.UpperBody)!.Value.Colors);

        Assert.Throws<ArgumentException>(() =>
            kiln.As(modA, () => Visuals.Set(player.Entity, VisualOverride.Recolor(VisualSlot.Glider, gold))));

        kiln.Capabilities.Override(Visuals.ColorsCapability, false);
        Assert.False(Visuals.ColorsAvailable);
        Assert.True(Visuals.Available);
        var ex = Assert.Throws<KilnUnavailableException>(() =>
            kiln.As(modA, () => Visuals.Set(player.Entity, VisualOverride.Recolor(VisualSlot.Head, gold))));
        Assert.Equal(Visuals.ColorsCapability, ex.Capability);
        kiln.As(modA, () => Visuals.Set(player.Entity, VisualOverride.Hide(VisualSlot.Head)));
    }

    [Fact]
    public void Two_loaded_mods_compose_by_priority_and_unload_restores_fallback()
    {
        using var kiln = new KilnHarness();
        var modA = kiln.Load<VisualsFakeModA>(new ModManifest("vis-a"));
        var modB = kiln.Load<VisualsFakeModB>(new ModManifest("vis-b"));
        kiln.Boot();
        var player = kiln.Players.Join("Tester");
        kiln.Step();

        Assert.True(Visuals.Available);
        Assert.True(Visuals.GliderAvailable);

        var changed = new List<(EntityId Entity, VisualSlot Slot)>();
        kiln.As(modA, () => Visuals.EffectiveChanged += (e, s) => changed.Add((e, s)));

        var helmA = new ItemId(111);
        var helmB = new ItemId(222);
        var gliderB = new ItemId(333);

        kiln.As(modA, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Head, helmA, priority: 0)));
        Assert.Equal(helmA, kiln.Visuals.Effective(player.Entity, VisualSlot.Head)!.Value.Item);
        Assert.Equal(1, kiln.Visuals.ActiveEntityCount);

        kiln.As(modB, () =>
        {
            Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Head, helmB, priority: 10));
            Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Glider, gliderB, priority: 0));
        });
        Assert.Equal(helmB, Visuals.Effective(player.Entity, VisualSlot.Head)!.Value.Item);
        Assert.Equal(gliderB, Visuals.Effective(player.Entity, VisualSlot.Glider)!.Value.Item);
        Assert.Equal(2, kiln.Visuals.EffectiveOf(player.Entity).Count);

        // Local preview overrides server Head on client without touching server EffectiveChanged
        kiln.Visuals.SetLocalPlayer(player.Entity);
        var previewHelm = new ItemId(999);
        kiln.As(modA, () => Visuals.SetLocalPreview(VisualOverride.Show(VisualSlot.Head, previewHelm)));
        Assert.Equal(previewHelm, Visuals.Effective(player.Entity, VisualSlot.Head)!.Value.Item);
        kiln.As(modA, () => Visuals.ClearLocalPreview(VisualSlot.Head));
        Assert.Equal(helmB, Visuals.Effective(player.Entity, VisualSlot.Head)!.Value.Item);

        // Unloading Mod B restores Mod A's Head and clears Glider!
        changed.Clear();
        kiln.Unload(modB);
        kiln.Step();

        Assert.Equal(helmA, Visuals.Effective(player.Entity, VisualSlot.Head)!.Value.Item);
        Assert.Null(Visuals.Effective(player.Entity, VisualSlot.Glider));
        Assert.Contains((player.Entity, VisualSlot.Head), changed);
        Assert.Contains((player.Entity, VisualSlot.Glider), changed);
        Assert.NotEmpty(kiln.Visuals.Calls);

        // Unloading Mod A removes its overrides and its EffectiveChanged subscription!
        changed.Clear();
        kiln.Unload(modA);
        kiln.Step();
        Assert.Null(Visuals.Effective(player.Entity, VisualSlot.Head));
        Assert.Empty(changed);
    }

    [Fact]
    public void Disabling_capabilities_turns_Available_off_and_throws_KilnUnavailableException()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<VisualsFakeModA>(new ModManifest("vis-cap"));
        kiln.Boot();
        var player = kiln.Players.Join("Tester");
        kiln.Step();

        kiln.Capabilities.Override(Visuals.EquipmentCapability, false);
        Assert.False(Visuals.Available);
        Assert.True(Visuals.GliderAvailable);

        var ex = Assert.Throws<KilnUnavailableException>(() =>
            kiln.As(mod, () => Visuals.Set(player.Entity, VisualOverride.Hide(VisualSlot.Head))));
        Assert.Equal(Visuals.EquipmentCapability, ex.Capability);

        kiln.Capabilities.Override(Visuals.GliderCapability, false);
        Assert.False(Visuals.GliderAvailable);
        var gex = Assert.Throws<KilnUnavailableException>(() =>
            kiln.As(mod, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Glider, new ItemId(55)))));
        Assert.Equal(Visuals.GliderCapability, gex.Capability);
    }

    [Fact]
    public void Batch_local_preview_and_reentrant_effective_changed_work_offline()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<VisualsFakeModA>(new ModManifest("vis-re"));
        kiln.Boot();
        var player = kiln.Players.Join("Tester");
        kiln.Step();
        kiln.Visuals.SetLocalPlayer(player.Entity);

        var events = new List<(EntityId Entity, VisualSlot Slot)>();
        var reentered = false;
        kiln.As(mod, () =>
        {
            Visuals.EffectiveChanged += (e, s) =>
            {
                events.Add((e, s));
                if (s == VisualSlot.Head && !reentered)
                {
                    reentered = true;
                    Visuals.Set(e, VisualOverride.Hide(VisualSlot.Shield));
                }
            };

            Visuals.Set(player.Entity, [
                VisualOverride.Show(VisualSlot.Head, new ItemId(10)),
                VisualOverride.Show(VisualSlot.Head, new ItemId(11)),
            ]);
            Visuals.SetLocalPreview([
                VisualOverride.Show(VisualSlot.Head, new ItemId(99)),
                VisualOverride.Hide(VisualSlot.UpperBody),
            ]);
        });

        Assert.Equal(new ItemId(99), Visuals.Effective(player.Entity, VisualSlot.Head)!.Value.Item);
        Assert.True(Visuals.Effective(player.Entity, VisualSlot.UpperBody)!.Value.Hidden);
        Assert.True(Visuals.Effective(player.Entity, VisualSlot.Shield)!.Value.Hidden);
        Assert.Contains((player.Entity, VisualSlot.Head), events);
        Assert.Contains((player.Entity, VisualSlot.Shield), events);

        kiln.As(mod, () => Visuals.ClearAllLocalPreview());
        Assert.Equal(new ItemId(11), Visuals.Effective(player.Entity, VisualSlot.Head)!.Value.Item);
        Assert.Null(Visuals.Effective(player.Entity, VisualSlot.UpperBody));
    }

    [Fact]
    public void Body_slots_compose_offline_and_hair_items_need_the_body_capability()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<VisualsFakeModA>(new ModManifest("vis-body"));
        kiln.Boot();
        var player = kiln.Players.Join("Tester");
        kiln.Step();

#pragma warning disable KILNX037 // experimental body slots
        var copper = new Color(0xb8, 0x73, 0x33);
        var hair = CharacterCatalog.HairColors[0];
        kiln.As(mod, () => Visuals.Set(player.Entity, [
            VisualOverride.Recolor(VisualSlot.Skin, VisualColors.All(copper)),
            VisualOverride.HairColor(VisualSlot.Hair, hair.Id),
            VisualOverride.Hide(VisualSlot.Beard),
        ]));
        Assert.Equal(VisualColors.All(copper), Visuals.Effective(player.Entity, VisualSlot.Skin)!.Value.Colors);
        Assert.Equal(hair.Id, Visuals.Effective(player.Entity, VisualSlot.Hair)!.Value.GradientColor);
        Assert.True(kiln.Visuals.EffectiveOf(player.Entity)[VisualSlot.Beard].Hidden);

        Assert.Throws<ArgumentException>(() =>
            kiln.As(mod, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Eyes, new ItemId(5)))));

        kiln.Capabilities.Override(Visuals.BodyCapability, false);
        var ex = Assert.Throws<KilnUnavailableException>(() =>
            kiln.As(mod, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Hair, new ItemId(77)))));
        Assert.Equal(Visuals.BodyCapability, ex.Capability);
        kiln.As(mod, () => Visuals.Set(player.Entity, VisualOverride.Recolor(VisualSlot.EyeBrows, VisualColors.All(copper))));
#pragma warning restore KILNX037
    }

    [Fact]
    public void Hair_style_and_colour_layer_apart_offline()
    {
        using var kiln = new KilnHarness();
        var styles = kiln.Load<VisualsFakeModA>(new ModManifest("vis-hair-style"));
        var tints = kiln.Load<VisualsFakeModB>(new ModManifest("vis-hair-tint"));
        kiln.Boot();
        var player = kiln.Players.Join("Tester");
        kiln.Step();

#pragma warning disable KILNX037 // experimental body slots
        var pink = new Color(0xff, 0x4f, 0xa0);
        kiln.As(styles, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Hair, new ItemId(77))));
        kiln.As(tints, () => Visuals.Set(player.Entity, VisualOverride.Recolor(VisualSlot.Hair, VisualColors.All(pink), priority: 10)));
        // the recolour wins the colour, the lower hairstyle keeps the style
        var hair = Visuals.Effective(player.Entity, VisualSlot.Hair)!.Value;
        Assert.Equal(new ItemId(77), hair.Item);
        Assert.Equal(VisualColors.All(pink), hair.Colors);

        // hiding wins the style and drops the colour
        kiln.As(styles, () => Visuals.Set(player.Entity, VisualOverride.Hide(VisualSlot.Hair)));
        hair = Visuals.Effective(player.Entity, VisualSlot.Hair)!.Value;
        Assert.True(hair.Hidden);
        Assert.Null(hair.Colors);
#pragma warning restore KILNX037
    }

    [Fact]
    public void Body_part_slots_compose_offline_and_need_the_body_parts_capability()
    {
        using var kiln = new KilnHarness();
        var mod = kiln.Load<VisualsFakeModA>(new ModManifest("vis-body-parts"));
        kiln.Boot();
        var player = kiln.Players.Join("Tester");
        kiln.Step();

#pragma warning disable KILNX037 // experimental body part slots
        Assert.True(Visuals.BodyPartsAvailable);
        kiln.As(mod, () => Visuals.Set(player.Entity, [
            VisualOverride.Show(VisualSlot.BodyChest, new ItemId(401), flags: VisualOverrideFlags.ApplyWhenEmpty),
            VisualOverride.Show(VisualSlot.BodyEyeBrow, new ItemId(402), flags: VisualOverrideFlags.ApplyWhenEmpty),
            VisualOverride.Hide(VisualSlot.BodyHands),
        ]));
        Assert.Equal(new ItemId(401), Visuals.Effective(player.Entity, VisualSlot.BodyChest)!.Value.Item);
        Assert.Equal(new ItemId(402), Visuals.Effective(player.Entity, VisualSlot.BodyEyeBrow)!.Value.Item);
        Assert.True(kiln.Visuals.EffectiveOf(player.Entity)[VisualSlot.BodyHands].Hidden);

        // Recolour and dye are refused on body-part slots.
        Assert.Throws<ArgumentException>(() =>
            kiln.As(mod, () => Visuals.Set(player.Entity, VisualOverride.Recolor(VisualSlot.BodyChest, VisualColors.All(new Color(1, 2, 3))))));
        Assert.Throws<ArgumentException>(() =>
            kiln.As(mod, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.BodyHead, new ItemId(1), dye: new ItemId(2)))));

        // Disabling visuals.body_parts blocks BodyChest but still allows Hair.
        kiln.Capabilities.Override(Visuals.BodyPartsCapability, false);
        Assert.False(Visuals.BodyPartsAvailable);
        var ex = Assert.Throws<KilnUnavailableException>(() =>
            kiln.As(mod, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.BodyChest, new ItemId(500)))));
        Assert.Equal(Visuals.BodyPartsCapability, ex.Capability);
        kiln.As(mod, () => Visuals.Set(player.Entity, VisualOverride.Show(VisualSlot.Hair, new ItemId(77))));
#pragma warning restore KILNX037
    }
}
