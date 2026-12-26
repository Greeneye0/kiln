// SPDX-License-Identifier: MIT
// The kit's fake behind Explosions.Explode (Kiln.Abilities, since 33.x in the kit). Explode reaches the game through one
// internal seam (Explosions.WorldOverride, an IExplosionWorld); this fake puts a recording world of the running harness
// behind it, so the library's own code runs offline: paths, carriers, configs, the budget, ExplosionSpec.Blockable's guard
// check and its refusal before any effect.
namespace Kiln.TestKit;

/// <summary>One harness's explosions: what was started, and whether each path's guard input is there.</summary>
internal sealed class ExplosionsFakeState
{
    public readonly object Lock = new();
    public bool GuardExact = true, GuardCarrier = true;
    public readonly List<FakeExplosion> Blasts = [];
    public uint NextEntity = 0x7000;
}

internal sealed class ExplosionsFake : IKitFake
{
    /// <summary>Not a native service: Explode runs on kiln.abilities, whose own fake this is not.</summary>
    public string Service => "kiln.abilities.explosions";

    public void Register() { }

    public void Start(KilnHarness harness)
    {
        Explosions.WorldOverride = new World(harness, KitFakes.State<ExplosionsFakeState>(harness));
        ExplosionGuard.Refresh();
    }

    internal static void Refresh(KilnHarness harness)
    {
        if (Explosions.WorldOverride is World w && ReferenceEquals(w.Harness, harness)) ExplosionGuard.Refresh();
    }

    public void BeforeStep(KilnHarness harness, ulong step)
    {
        if (Explosions.WorldOverride is World w && ReferenceEquals(w.Harness, harness)) w.Advance();
    }

    public void End(KilnHarness harness)
    {
        if (Explosions.WorldOverride is not World w || !ReferenceEquals(w.Harness, harness)) return;
        Explosions.WorldOverride = null;
        w.Advance(cancel: true);
    }

    public void AddCoverage(List<CoverageRow> rows) =>
        rows.Add(new CoverageRow("Explosions", CoverageKind.RecordingFake, [Explosions.GuardExactCapability, Explosions.GuardCarrierCapability],
            "Explosions.Explode's own code on a recording world (KilnHarness.Explosions): the path, carrier and configs, the per-mod budget, " +
            "ExplosionSpec.Blockable (written only when set, refused before any effect where a path's guard input is switched off), each blast " +
            "recorded once. Not modelled: hits, damage, guarding, the look, zones and the ground (a crater always digs; nothing loads)."));

    private sealed class World(KilnHarness harness, ExplosionsFakeState s) : IExplosionWorld
    {
        public KilnHarness Harness => harness;

        public string? Unavailable() => null;
        // as Explosions' own world: a player's id is their slot, which the next player in it gets, so the serial is
        // EntityRef's (the session stamp of a player, a spawn's); 0 for an owner that is gone
        public ulong OwnerSerial(EntityId owner)
        {
            var now = EntityRef.Of(owner);
            return now.IsNone ? 0 : now.Serial != 0 ? now.Serial : ExplosionCore.Unstamped;
        }
        public ulong Step => harness.CurrentStep;

        public ExplosionBudget LocalBudget { get; } = new();
        private readonly Queue<TaskCompletionSource> _waiting = new();

        public Task NextTick()
        {
            if (ModContext.CurrentMod is { } mod) return NextTickOf(mod);
            // KilnHarness.Run has no mod scheduler. Complete on the harness thread, in ticket order.
            var next = new TaskCompletionSource();
            _waiting.Enqueue(next);
            return next.Task;
        }

        public void Advance(bool cancel = false)
        {
            // Calls still over budget rejoin the queue for the following step.
            for (var n = _waiting.Count; n > 0; n--)
            {
                var next = _waiting.Dequeue();
                if (cancel) next.TrySetCanceled();
                else next.TrySetResult();
            }
        }

        private static async Task NextTickOf(ModContext mod) => await mod.Scheduler.NextTick();

        public Guid? Template(string name)
        {
            // a stable id per name (the fake knows every vanilla template Explode borrows)
            var b = new byte[16];
            BitConverter.GetBytes(AbilitiesNative.Fnv(name)).CopyTo(b, 0);
            return new Guid(b);
        }

        public string? EnsureProgram(bool guarded) => null;

        public string? GuardInput(ExplosionPath path, Guid? template, bool crater = false)
        {
            lock (s.Lock)
                return path == ExplosionPath.Exact
                    ? s.GuardExact ? null : "the test switched the exact path's guard input off (KilnHarness.Explosions.GuardExact)"
                    : s.GuardCarrier ? null : "the test switched the carrier path's guard input off (KilnHarness.Explosions.GuardCarrier)";
        }

        public (EntityId Entity, string? Error) RunImpact(Guid template, WorldPosition at, EntityId root, ImpactConfigs configs)
        {
            lock (s.Lock)
            {
                var e = new EntityId(s.NextEntity++);
                var name = TemplateName(template);
                // the look of an exact blast waits past its life: a show, not a blast; the crater is not a blast either
                if (!configs.ContainsKey("WaitTime") && name != ExplosionCore.TerraformTemplate)
                    s.Blasts.Add(new FakeExplosion(ExplosionPath.Carrier, at, root, name, Choice(configs), harness.CurrentStep));
                return (e, null);
            }
        }

        public (EntityId Entity, string? Error) RunProgram(Guid program, WorldPosition at, EntityId root, ImpactConfigs configs)
        {
            lock (s.Lock)
            {
                var e = new EntityId(s.NextEntity++);
                s.Blasts.Add(new FakeExplosion(ExplosionPath.Exact, at, root, "", program == ExplosionCore.GuardProgram ? Choice(configs) : null, harness.CurrentStep));
                return (e, null);
            }
        }

        // what the blast's own configs pass to the game's guard input (null: nothing written, the path's own)
        private static bool? Choice(ImpactConfigs c) =>
            c.TryGetValue(ExplosionCore.CanBeBlockedKey, out var v) && v is bool b ? b : null;

        private static string TemplateName(Guid template)
        {
            foreach (var c in ExplosionCore.Carriers)
                if (BitConverter.ToUInt32(template.ToByteArray(), 0) == AbilitiesNative.Fnv(c.Name)) return c.Name;
            return BitConverter.ToUInt32(template.ToByteArray(), 0) == AbilitiesNative.Fnv(ExplosionCore.TerraformTemplate)
                ? ExplosionCore.TerraformTemplate : template.ToString();
        }

        public uint? PushBackRaw(PushBack value) => (uint)value;
        public uint? ReactionRaw(HitReaction value) => (uint)value;
        public uint? EditRaw(TerrainEdit value) => (uint)value;
        public bool ZonesHere => false;
        public uint ZoneDenies(EntityId actor, WorldPosition center, double radius) => 0;
        public string? Exempt(EntityId impact, int steps) => null;
        public Task<bool?> Load(WorldPosition center, double radius, TimeSpan timeout) => Task.FromResult<bool?>(true);
        public string? Keep(WorldPosition center, double radius) => null;
        public bool ArmAnswers() => true;
        public Task<TerrainAnswer?> Answer(object owner, EntityId impact, TimeSpan timeout) => Task.FromResult<TerrainAnswer?>(new TerrainAnswer(0, 1));
    }
}
