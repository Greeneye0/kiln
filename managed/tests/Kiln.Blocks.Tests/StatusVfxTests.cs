// SPDX-License-Identifier: MIT
using System.Numerics;
using Xunit;

namespace Kiln.BlockTests;

public sealed class StatusVfxTests
{
    private static (ModBlocks Mod, Guid Id) WithAura(string modName, bool loop = true)
    {
        var mod = new ModBlocks(modName, 1) { ReadyHooked = true };
        var block = new VfxBlock
        {
            Particles = [loop ? new ParticleBlock { Rate = 14, Lifetime = 1.2f }
                              : new ParticleBlock { Burst = 5, Lifetime = 0.5f }],
        };
        var (handle, _, _) = Compiler.Lower(mod, "aura", block);
        mod.Handles["aura"] = handle;
        return (mod, handle.Guid);
    }

    [Theory]
    [InlineData("buff")]
    [InlineData("debuff")]
    public void A_looping_custom_aura_uses_its_buff_target_from_start_to_shutdown(string kind)
    {
        var (mod, id) = WithAura($"aura-{kind}");
        var status = BlockJson.Parse<StatusBlock>($$"""
            { "name":"Ward", "kind":"{{kind}}", "seconds":600,
              "vfx":{"name":"aura","slot":"chest","tint":"#9b7bff","parameters":{"count":0.5} } }
            """);
        var low = Compiler.Lower(mod, "ward", status).Low;
        var program = mod.Programs.Values.Single(p => p.Key == "ward.status").Listing;
        Assert.Contains("getBuffTarget", program);
        Assert.Contains("statusStarted", program);
        Assert.Contains("statusEnded", program);
        Assert.Empty(low.Json["buffRules"]!["whileApplied"]!.AsArray());
        using var view = new Viewer(mod.Id);
        view.Watch();
        low.RunAfterCommitForTests();
        var tag = StatusControls.TagOf(mod.Id, "ward");
        var holder = new EntityId(kind == "buff" ? 1u : 2001u);
        Signal(tag, holder);
        Viewer.Draw();
        var (aura, entry) = Assert.Single(view.Shown);
        Assert.Equal(id, aura.Id.Guid);
        Assert.Equal(holder, entry.Key.Holder);
        Assert.Equal(Slot.Chest, aura.Slot);
        var values = aura.Parameters!.Items;
        Assert.Equal(new byte[] { 0x9b, 0x7b, 0xff, 0xff }, values.Single(p => p.Name == "color").Data);
        Assert.Equal(0.5f, BitConverter.ToSingle(values.Single(p => p.Name == "count").Data));
        Signal(tag, holder, 2);
        Signal(tag, holder, 1, end: true);
        Viewer.Draw();
        Assert.Single(view.Shown);
        Assert.Empty(view.Stopped);
        Signal(tag, holder, 2, end: true);
        Viewer.Draw();
        Assert.Equal([1u], view.Stopped);
    }

    private static void Signal(uint tag, EntityId holder, uint impact = 1, bool end = false) =>
        StatusControls.OnSignal(new ImpactSignalEvent(new ImpactRef(impact, 2, new EntityId(3000), new EntityId(3)),
            end ? tag | StatusControls.EndBit : tag, 0, 0, BitConverter.GetBytes(holder.Value), 1));

    private sealed class Viewer(string mod) : IDisposable
    {
        internal readonly List<(StatusControls.Aura Aura, StatusAuras.Entry Entry)> Shown = [];
        internal readonly List<uint> Stopped = [];
        private readonly Func<StatusControls.Aura, StatusAuras.Entry, VfxHandle> _play = StatusAuras.Play;
        private readonly Func<VfxHandle, bool> _alive = StatusAuras.Alive;
        private readonly Action<VfxHandle> _stop = StatusAuras.Stop;

        internal void Watch()
        {
            StatusAuras.Play = (a, e) => { Shown.Add((a, e)); return new VfxHandle((uint)Shown.Count); };
            StatusAuras.Alive = h => !Stopped.Contains(h.Value);
            StatusAuras.Stop = h => Stopped.Add(h.Value);
        }

        internal static StatusAuras.Entry[] Active() =>
            StatusControls.ActiveAuras().Select(k => new StatusAuras.Entry(k, new WorldPosition(1, 2, 3))).ToArray();

        internal static void Draw() => StatusAuras.Apply(Active(), 1);

        public void Dispose()
        {
            StatusControls.Forget(mod);
            StatusAuras.Clear();
            StatusAuras.Play = _play;
            StatusAuras.Alive = _alive;
            StatusAuras.Stop = _stop;
        }
    }

    [Fact]
    public void A_status_with_a_shield_uses_one_pair_of_signals_and_ends_its_own_loop()
    {
        var (mod, _) = WithAura("aura-ward");
        using var view = new Viewer(mod.Id);
        view.Watch();
        Compiler.Lower(mod, "ward", BlockJson.Parse<StatusBlock>("""
            { "name":"Ward", "kind":"buff", "seconds":600, "absorbs":{"amount":50},
              "vfx":{"name":"aura","slot":"chest","tint":"#7fe0c8","size":2,"parameters":{"count":1.6} } }
            """)).Low.RunAfterCommitForTests();
        var tag = StatusControls.TagOf(mod.Id, "ward");
        var holder = new EntityId(1);
        Signal(tag, holder);
        Viewer.Draw();
        Assert.Equal(50, StatusControls.HeldOf(holder, tag)!.Pool);
        var values = Assert.Single(view.Shown).Aura.Parameters!.Items;
        Assert.Equal(new byte[] { 0x7f, 0xe0, 0xc8, 0xff }, values.Single(p => p.Name == "color").Data);
        Assert.Equal(1.6f, BitConverter.ToSingle(values.Single(p => p.Name == "count").Data));
        Assert.Equal(2f, BitConverter.ToSingle(values.Single(p => p.Name == "size").Data));
        Signal(tag, holder, end: true);
        Viewer.Draw();
        Assert.Null(StatusControls.HeldOf(holder, tag));
        Assert.Equal([1u], view.Stopped);
    }

    [Fact]
    public void The_root_offset_follows_the_holder_and_reuse_of_an_entity_id_is_a_new_play()
    {
        var (mod, _) = WithAura("aura-ring");
        using var view = new Viewer(mod.Id);
        view.Watch();
        Compiler.Lower(mod, "ring", BlockJson.Parse<StatusBlock>(
            """{"name":"Ring","seconds":60,"vfx":{"name":"aura","offset":[0,0.3,0]}}""")).Low.RunAfterCommitForTests();
        var tag = StatusControls.TagOf(mod.Id, "ring");
        var holder = new EntityId(2);
        Signal(tag, holder);
        Viewer.Draw();
        var (aura, _) = Assert.Single(view.Shown);
        Assert.Equal(Slot.Root, aura.Slot);
        Assert.Equal(new Vector3(0, 0.3f, 0), aura.Offset.Local);
        Assert.Null(aura.Parameters);

        StatusControls.Drop(holder);
        Signal(tag, holder, 2);
        Viewer.Draw();
        Assert.Equal([1u], view.Stopped);
        Assert.Equal(2, view.Shown.Count);
        StatusControls.WorldEnded();
        Assert.Equal([1u, 2u], view.Stopped);
        Assert.Empty(Viewer.Active());
    }

    [Fact]
    public void A_late_peer_gets_only_nearby_holders_and_catches_up_after_range_changes_or_a_failed_send()
    {
        var (mod, _) = WithAura("aura-rejoin");
        using var view = new Viewer(mod.Id);
        view.Watch();
        Compiler.Lower(mod, "glow", new StatusBlock { Name = "Glow", Seconds = 300, Vfx = "aura" }).Low.RunAfterCommitForTests();
        var tag = StatusControls.TagOf(mod.Id, "glow");
        Signal(tag, new EntityId(2001));
        Signal(tag, new EntityId(2002));
        var active = Viewer.Active().ToList();
        active[1] = active[1] with { At = new WorldPosition(1000, 0, 0) };
        var audience = new StatusAuras.Audience();
        var sends = 0;
        bool Deliver(StatusAuras.Snapshot message)
        {
            sends++;
            var w = new NetWriter();
            StatusAuras.Encode(message, w);
            var r = new NetReader(w.WrittenSpan);
            var snapshot = StatusAuras.Decode(ref r);
            Assert.True(r.End);
            Assert.Equal(message.Entries, snapshot.Entries);
            StatusAuras.Apply(snapshot.Entries, 1);
            return true;
        }
        WorldPosition here = new(0, 0, 0);
        var near = StatusAuras.Visible(active, here);
        Assert.Single(near);
        var initialStep = 500ul;
        audience.Update(near, initialStep, _ => false);
        audience.Update(near, initialStep + 1, Deliver);
        Assert.Single(view.Shown);
        var moving = near[0] with { At = new WorldPosition(20, 0, 0) };
        audience.Update([moving], initialStep + 2, Deliver);
        Assert.Equal(1, sends); // a moving holder doesn't need network updates for an attachment
        audience.Update([moving], initialStep + 1 + StatusAuras.RefreshSteps, Deliver);
        Assert.Equal(2, sends);
        Assert.Single(view.Shown);
        var away = StatusAuras.Visible(active, new WorldPosition(500, 0, 0));
        Assert.False(audience.Update(away, 699, _ => false));
        Assert.True(audience.Update(away, 700, Deliver));
        Assert.Equal([1u], view.Stopped);
        audience.Update(near, 701, Deliver);
        Assert.Equal(2, view.Shown.Count);
        new StatusAuras.Audience().Update(near, 702, Deliver);
        Assert.Equal(5, sends);
        Assert.Equal(2, view.Shown.Count);
        StatusControls.Forget(mod.Id);
        Assert.Equal([1u, 2u], view.Stopped);
        StatusAuras.Apply(near, 2); // a peer missing the status cannot play somebody else's VFX
        Assert.Equal(2, view.Shown.Count);
    }

    [Fact]
    public void A_peer_can_retry_an_attachment_and_a_new_client_world_drops_the_old_handle()
    {
        var (mod, _) = WithAura("aura-visibility");
        using var view = new Viewer(mod.Id);
        view.Watch();
        Compiler.Lower(mod, "glow", new StatusBlock { Name = "Glow", Seconds = 300, Vfx = "aura" }).Low.RunAfterCommitForTests();
        Signal(StatusControls.TagOf(mod.Id, "glow"), new EntityId(2001));
        var entries = Viewer.Active();
        StatusAuras.Apply(entries, 1);
        StatusAuras.Alive = h => h.Value != 1;
        StatusAuras.Apply(entries, 1);
        StatusAuras.Apply(entries, 1);
        Assert.Equal(2, view.Shown.Count);
        StatusAuras.Apply(entries, 2);
        Assert.Equal([2u], view.Stopped);
        Assert.Equal(3, view.Shown.Count);
    }

    [Fact]
    public void Snapshot_size_is_bounded_and_a_truncated_or_oversized_message_is_rejected()
    {
        var entries = Enumerable.Range(1, 300).Select(i =>
            new StatusAuras.Entry(new StatusAuras.Key(new EntityId((uint)i), Guid.NewGuid(), i), new WorldPosition(i / 10.0, 0, 0))).ToList();
        Assert.Throws<ArgumentOutOfRangeException>(() => StatusAuras.Encode(new(entries.ToArray()), new NetWriter()));
        var visible = StatusAuras.Visible(entries, new WorldPosition());
        Assert.Equal(StatusAuras.MaxVisible, visible.Length);
        Assert.Equal(entries[0], visible[0]);
        Assert.Single(StatusAuras.Visible(entries, new WorldPosition(), 1));
        static void Read(byte[] bytes)
        {
            var r = new NetReader(bytes);
            StatusAuras.Decode(ref r);
        }
        Assert.Throws<NetFormatException>(() => Read([1, 0]));
        Assert.Throws<NetFormatException>(() => Read([255, 255]));
    }
}
