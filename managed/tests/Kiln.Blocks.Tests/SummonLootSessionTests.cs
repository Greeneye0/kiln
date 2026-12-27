// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.BlockTests;

public sealed partial class DeliveryChannelZoneTests
{
    private sealed class SummonSource : IKilnBackend, IEntitySerialSource
    {
        public ulong Serial = 1;
        public bool TryGetSerial(EntityId entity, out ulong serial) { serial = Serial; return true; }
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
}
