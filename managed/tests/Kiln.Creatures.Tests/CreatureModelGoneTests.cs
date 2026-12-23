// SPDX-License-Identifier: MIT
// CreatureRef.Model (since 0.2.0-dev.33.28): when the server drops the row of a creature that is gone, its layers go
// with it, so nothing piles up on a long-running server and the same choice can be made again.
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

[Collection("CreatureModels")]
public sealed class CreatureModelGoneTests : IDisposable
{
    private static readonly Guid Horse = new("11111111-1111-1111-1111-111111111111");
    private static readonly GameModelRef Armour = GameModelRef.Model(new("bbbbbbbb-0000-0000-0000-000000000000"));
    private static readonly EntityId E = new(7001);

    private sealed class Game : ICreatureModelHost
    {
        public bool Available => true;
        public bool IsServer => true;
        public bool IsClient => false;
        public uint ClientWorldSession => 0;
        public uint ServerWorldSession => 1;
        public int MaxMessageBytes => CreatureModelWire.MaxMessageBytes;
        public long NowMs { get; set; }
        public Guid? There { get; set; } = Horse;
        public void Broadcast(ushort message, byte[] body) { }
        public void Send(object peer, ushort message, byte[] body) { }
        public int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags) => VisualsNative.Ok;
        public int NativeState(uint entity, out CreatureModelDrawn state)
        {
            state = default;
            return VisualsNative.ErrNotFound;
        }
        public Guid? ModelOf(GameModelRef model) => null;
        public Guid? Template(EntityId entity) => There;
        public bool InClientWorld(EntityId entity) => false;
        public void Raise(CreatureModelChangedEvent ev) { }
        public void Log(LogLevel level, string text) { }
    }

    private readonly Game _game = new();
    private readonly Func<EntityId, (Guid Template, ulong Serial)?> _identity = CreatureModelLayers.Identity;

    public CreatureModelGoneTests()
    {
        CreatureModelSync.Reset(_game);
        CreatureModelLayers.Clear();
        CreatureModelLayers.Identity = _ => (Horse, 0);  // a build that can't tell one incarnation from the next
    }

    public void Dispose()
    {
        CreatureModelLayers.Clear();
        CreatureModelLayers.Identity = _identity;
        CreatureModelSync.Reset();
    }

    [Fact]
    public void A_creature_that_is_gone_takes_its_layers_with_it()
    {
        Assert.True(CreatureModelLayers.Set(11, E, Armour));
        CreatureModelSync.ServerTick();
        _game.There = null;
        for (var i = 0; i < 2; i++)
        {
            _game.NowMs += 1500;
            CreatureModelSync.ServerTick();
        }
        Assert.Empty(CreatureModelSync.Held);

        _game.There = Horse;
        Assert.True(CreatureModelLayers.Set(11, E, Armour));  // not "nothing changed": the games are told again
        Assert.Equal(Armour.ModelId, CreatureModelSync.Held[E.Value].Model);
    }
}
