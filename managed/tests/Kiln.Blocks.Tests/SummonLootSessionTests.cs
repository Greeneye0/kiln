// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.BlockTests;

public sealed partial class DeliveryChannelZoneTests
{
    private sealed class SummonSource : IKilnBackend, IEntitySerialSource
    {
        public ulong Serial = 1;
        public bool Gone;  // no entity has the id any more: no serial to read
        public bool TryGetSerial(EntityId entity, out ulong serial) { serial = Serial; return !Gone; }
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public nint Service(string name, uint minVersion) => 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    [Fact]
    public void A_new_victim_with_a_dead_summons_id_keeps_its_drops()
    {
        var previous = (Backend.Current, IdentitySources.Entities);
        var source = new SummonSource();
        var id = new EntityId(7701);
        var table = new SummonTable(new NoWorld());
        try
        {
            Backend.Current = source;
            IdentitySources.Entities = source;
            SummonLoot.Died(id);
            source.Serial++;
            Assert.False(SummonLoot.Takes(id, table));
            SummonLoot.Died(id);
            source.Serial = 0; // an entity exists here, but carries no stamp, unlike the tracked summon
            Assert.False(SummonLoot.Takes(id, table));
            source.Serial = 2;
            Assert.True(SummonLoot.Takes(id, table));
            Assert.False(SummonLoot.Takes(id, table));
        }
        finally { (Backend.Current, IdentitySources.Entities) = previous; }
    }

    // kiln#478: a NoLoot summon dies and its body gives no drops event. Within the minute a wild creature gets its id and
    // dies elsewhere, and its drops come after its body is gone, so no serial tells the two apart: the place does.
    [Fact]
    public void A_wild_creature_that_gets_a_dead_summons_id_and_dies_elsewhere_keeps_its_drops()
    {
        var previous = (Backend.Current, IdentitySources.Entities, SummonLoot.PlaceOf);
        var source = new SummonSource();
        var id = new EntityId(7702);
        var table = new SummonTable(new NoWorld());
        try
        {
            Backend.Current = source;
            IdentitySources.Entities = source;
            SummonLoot.PlaceOf = _ => new WorldPosition(100, 20, 100);
            SummonLoot.Died(id);
            source.Gone = true;
            Assert.False(SummonLoot.Takes(id, table, new WorldPosition(160, 20, 100)));  // the wild creature's bag stays
            Assert.True(SummonLoot.Takes(id, table, new WorldPosition(102, 20, 99)));    // the summon's own, late, still goes
            Assert.False(SummonLoot.Takes(id, table, new WorldPosition(102, 20, 99)));   // once

            SummonLoot.PlaceOf = _ => null;  // where the summon died cannot be read: as before
            source.Gone = false;
            SummonLoot.Died(id);
            source.Gone = true;
            Assert.True(SummonLoot.Takes(id, table, new WorldPosition(160, 20, 100)));
        }
        finally { (Backend.Current, IdentitySources.Entities, SummonLoot.PlaceOf) = previous; }
    }
}
