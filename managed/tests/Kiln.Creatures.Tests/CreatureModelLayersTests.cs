// SPDX-License-Identifier: MIT
// CreatureRef.Model's per-mod layers (since 0.2.0-dev.33.28): the newest layer wins, a mod's go when it drops them or
// unloads, a reused id is another creature, and what wins is what the games are told.
using Kiln;
using Xunit;

namespace Kiln.CreaturesTests;

/// <summary>CreatureModelSync and CreatureModelLayers are one per process: their tests run alone.</summary>
[CollectionDefinition("CreatureModels", DisableParallelization = true)]
public sealed class CreatureModelsCollection;

[Collection("CreatureModels")]
public sealed class CreatureModelLayersTests : IDisposable
{
    private static readonly Guid Horse = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Deer = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Own = new("aaaaaaaa-0000-0000-0000-000000000000");
    private static readonly GameModelRef Armour = GameModelRef.Model(new("bbbbbbbb-0000-0000-0000-000000000000"));
    private static readonly GameModelRef Cloth = GameModelRef.Model(new("cccccccc-0000-0000-0000-000000000000"));
    private static readonly EntityId E = new(7001);
    private const ulong ModA = 11, ModB = 12;

    private sealed class Game : ICreatureModelHost
    {
        public bool Available { get; set; } = true;
        public bool IsServer => true;
        public bool IsClient => false;  // a dedicated server: it only tells the others
        public uint ClientWorldSession => 0;
        public uint ServerWorldSession => 1;
        public int MaxMessageBytes => CreatureModelWire.MaxMessageBytes;
        public long NowMs => 0;
        public void Broadcast(ushort message, byte[] body) { }
        public void Send(object peer, ushort message, byte[] body) { }
        public int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags) => VisualsNative.Ok;
        public int NativeState(uint entity, out CreatureModelDrawn state)
        {
            state = default;
            return VisualsNative.ErrNotFound;
        }
        public Guid? ModelOf(GameModelRef model) => null;
        public Guid? Template(EntityId entity) => Horse;
        public bool InClientWorld(EntityId entity) => false;
        public void Raise(CreatureModelChangedEvent ev) { }
        public void Log(LogLevel level, string text) { }
    }

    private readonly Game _game = new();
    private readonly Func<EntityId, (Guid Template, ulong Serial)?> _identity = CreatureModelLayers.Identity;
    private readonly Func<Guid, Guid> _own = CreatureModelLayers.OwnModel;
    private (Guid Template, ulong Serial)? _who = (Horse, 5);

    public CreatureModelLayersTests()
    {
        CreatureModelSync.Reset(_game);
        CreatureModelLayers.Clear();
        CreatureModelLayers.Identity = _ => _who;
        CreatureModelLayers.OwnModel = _ => Own;
    }

    public void Dispose()
    {
        CreatureModelLayers.Clear();
        CreatureModelLayers.Identity = _identity;
        CreatureModelLayers.OwnModel = _own;
        CreatureModelSync.Reset();
    }

    private static Guid? Told() => CreatureModelSync.Held.TryGetValue(E.Value, out var row) ? row.Model : null;

    [Fact]
    public void The_newest_layer_wins_and_each_mod_takes_back_only_its_own()
    {
        Assert.Equal(GameModelRef.Model(Own), CreatureModelLayers.Get(E));
        Assert.True(CreatureModelLayers.Set(ModA, E, Armour));
        Assert.True(CreatureModelLayers.Set(ModB, E, Cloth));
        Assert.Equal(Cloth, CreatureModelLayers.Get(E));
        Assert.Equal(Cloth.ModelId, Told());
        Assert.False(CreatureModelLayers.Set(ModB, E, Cloth));  // nothing changed

        Assert.Equal(1, CreatureModelLayers.Drop(ModB, E));
        Assert.Equal(Armour, CreatureModelLayers.Get(E));
        Assert.Equal(Armour.ModelId, Told());
        Assert.Equal(0, CreatureModelLayers.Drop(ModB, E));

        Assert.True(CreatureModelLayers.Set(ModA, E, GameModelRef.None));  // None drops the layer
        Assert.Null(Told());
        Assert.Equal(GameModelRef.Model(Own), CreatureModelLayers.Get(E));
        Assert.False(CreatureModelLayers.Set(ModA, E, GameModelRef.None));
    }

    [Fact]
    public void A_mod_that_unloads_takes_its_layers_with_it()
    {
        CreatureModelLayers.Set(ModA, E, Armour);
        CreatureModelLayers.Set(ModB, E, Cloth);
        CreatureModelLayers.Retire(ModB);
        Assert.Equal(Armour.ModelId, Told());
        CreatureModelLayers.Retire(ModA);
        Assert.Null(Told());
    }

    [Fact]
    public void A_reused_id_starts_without_the_old_creatures_model()
    {
        CreatureModelLayers.Set(ModA, E, Armour);
        _who = (Deer, 9);
        Assert.Equal(GameModelRef.Model(Own), CreatureModelLayers.Get(E));
        Assert.Equal(0, CreatureModelLayers.Drop(ModA, E));
    }

    [Fact]
    public void A_variant_goes_out_with_the_winning_model()
    {
        CreatureModelLayers.SetVariant(E, "mod:striped");
        Assert.Equal("mod:striped", CreatureModelSync.Held[E.Value].Variant);
        Assert.Equal(Guid.Empty, Told());
        CreatureModelLayers.Set(ModA, E, Armour);
        Assert.Equal(("mod:striped", Armour.ModelId), (CreatureModelSync.Held[E.Value].Variant, Told()));
        CreatureModelLayers.Set(ModA, E, GameModelRef.None);
        Assert.Equal("mod:striped", CreatureModelSync.Held[E.Value].Variant);
    }

    [Fact]
    public void A_gone_creature_and_a_missing_capability_are_said_plainly()
    {
        _game.Available = false;
        Assert.Throws<KilnUnavailableException>(() => CreatureModelLayers.Set(ModA, E, Armour));
        _game.Available = true;
        _who = null;
        Assert.Throws<KeyNotFoundException>(() => CreatureModelLayers.Set(ModA, E, Armour));
        Assert.Throws<KeyNotFoundException>(() => CreatureModelLayers.Get(E));
    }

    [Fact]
    public void A_new_server_world_forgets_every_layer()
    {
        CreatureModelLayers.Set(ModA, E, Armour);
        CreatureModelSync.ClearAll();
        Assert.Null(Told());
        Assert.Equal(GameModelRef.Model(Own), CreatureModelLayers.Get(E));
    }
}
