// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Add a loaded Flame Altar for tests of <see cref="global::Kiln.Players.SetRespawnAltar"/>.
    /// <paramref name="denyChanges"/> scripts a veto. The harness uses the player's group rights, a synthetic
    /// character for each connection and an in-memory preference that lasts for this harness.</summary>
    public void AddRespawnAltar(EntityId altar, Guid baseId, WorldPosition position, bool denyChanges = false)
    {
        if (altar.IsNone || baseId == Guid.Empty) throw new ArgumentException("an altar needs an entity and a base id");
        KitFakes.State<RespawnChoiceFake.World>(this).Altars.Add(altar, (baseId, position, denyChanges));
    }
}

internal sealed class RespawnChoiceFake : IKitFake
{
    public string Service => "kiln.players.respawn_choice";
    public void Register() => FakeTables.Features([Players.PreferredAltarCapability, Players.RespawnChoiceCapability]);
    public void Start(KilnHarness harness)
    {
        var world = KitFakes.State<World>(harness);
        world.HasServer = harness.Options.Side != HarnessSide.JoinedClient;
        Players.ScriptedRespawnWorld = world;
        ServiceCaps.TakeBackOff(Players.PreferredAltarCapability);
        ServiceCaps.Report(Players.RespawnChoiceCapability, CapabilityState.Available);
    }
    public void BeforeStep(KilnHarness harness, ulong step) { }
    public void End(KilnHarness harness) => Players.ScriptedRespawnWorld = null;
    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new CoverageRow("Preferred spawn altar", CoverageKind.RecordingFake,
        [Players.PreferredAltarCapability, Players.RespawnChoiceCapability],
        "Loaded altars, group rights, scripted veto, shared choice and immediate readback. No game save, " +
        "native protection rules, gameplay event or character checkpoint."));

    internal sealed class World : IRespawnChoiceWorld
    {
        internal readonly Dictionary<EntityId, (Guid Base, WorldPosition At, bool Deny)> Altars = [];
        private readonly Dictionary<(EntityId, uint, ulong), Guid> _characters = [];
        private Guid _preferred;
        public long Session => Lifecycle.ServerSession;
        public uint IncarnationOf(EntityId entity) => entity.Value; // one incarnation per ID in this harness
        internal bool HasServer;
        public bool OnTickThread => HasServer && Game.IsTickThread && Lifecycle.Phase is ServerPhase.Starting or ServerPhase.Running;

        public RespawnChoicePlayer? Player(EntityId player)
        {
            if (Players.Find(player) is not { } p) return null;
            var key = (player, p.Handle, p.JoinedStep);
            if (!_characters.TryGetValue(key, out var id)) _characters[key] = id = Guid.NewGuid();
            return new(p.InGame, p.PermissionsKnown, p.Permissions, p.Handle, p.JoinedStep, id);
        }

        public RespawnChoiceAltarFacts? Altar(EntityId altar) =>
            Altars.TryGetValue(altar, out var a) ? new(a.Base, RespawnKind.Base, a.At) : null;
        public RespawnChoiceProgress Progress() => new(true, new EntityId(90000), _preferred, null);
        public RespawnAltar Resolve(Guid baseId)
        {
            foreach (var (entity, a) in Altars)
                if (a.Base == baseId) return new(baseId, entity, a.At);
            return new(baseId, EntityId.None, null);
        }

        public string? Veto(EntityId player, EntityId altar, WorldPosition? at) =>
            Altars[altar].Deny ? "the test's altar veto refused the change" : null;
        public Task<RespawnChoiceWrite> Write(EntityId progress, Guid baseId)
        {
            _preferred = baseId;
            return Task.FromResult(new RespawnChoiceWrite(true, false, null));
        }
    }
}
