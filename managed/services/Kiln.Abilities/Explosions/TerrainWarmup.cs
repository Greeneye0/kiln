// SPDX-License-Identifier: MIT
// The first Terrain.Damage of a process spent its step compiling: in a release build 7.4 to 8.5 ms of a 7.8 to 9.1 ms
// first call in the blast's core (a fake game), 0.2 ms for the second. When an installed mod calls it (FirstUse), Kiln
// runs the core once at the server's start, on a pool thread, against a world that does nothing, and compiles the methods
// of the real one. Nothing of the game is read or written, and no mod's budget is touched.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

internal static class TerrainWarmup
{
    /// <summary>This process's warm-up; null while none was wanted.</summary>
    internal static Task? Started;

    internal static void StartIfExpected()
    {
        if (!FirstUse.TerrainDamage || Started is not null) return;
        Started = Task.Run(async () =>
        {
            try { await Warm(); }
            catch (Exception) { }  // a warm-up that fails costs only what the first blast cost before
        });
    }

    internal static async Task Warm()
    {
        await Rehearse();
        foreach (var type in new[] { typeof(Explosions), typeof(ExplosionWorld), typeof(TerrainAnswers),
                     typeof(TerrainAnswerTracker), typeof(ReflectedEnum<TerrainEdit>) })
            Compile(type);
    }

    /// <summary>One terrain blast through every step of the core, against <see cref="NoWorld"/>.</summary>
    internal static Task<TerrainDamageResult> Rehearse() =>
        new ExplosionCore(new NoWorld()).Damage(new object(), default, 2f, TerrainStrength.Tnt,
            new TerrainDamageOptions { Keep = true });

    private static void Compile(Type type)
    {
        const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
                                 BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var method in type.GetMethods(all))
            if (!method.IsAbstract && !method.ContainsGenericParameters) RuntimeHelpers.PrepareMethod(method.MethodHandle);
        foreach (var nested in type.GetNestedTypes(all))  // the state machines of its async methods, its lambdas
            if (!nested.ContainsGenericParameters) Compile(nested);
    }

    // Answers every step of a blast at once. ArmAnswers is false so that the wait for the next step is compiled too.
    private sealed class NoWorld : IExplosionWorld
    {
        public ExplosionBudget? LocalBudget { get; } = new();
        public string? Unavailable() => null;
        public ulong OwnerSerial(EntityId owner) => 1;
        public ulong Step => 1;
        public Task NextTick() => Task.CompletedTask;
        public Guid? Template(string name) => Guid.Empty;
        public string? EnsureProgram(bool guarded) => null;
        public string? GuardInput(ExplosionPath path, Guid? template, bool crater = false) => null;
        public (EntityId Entity, string? Error) RunImpact(Guid template, WorldPosition at, EntityId root, ImpactConfigs configs) =>
            (new EntityId(1), null);
        public (EntityId Entity, string? Error) RunProgram(Guid program, WorldPosition at, EntityId root, ImpactConfigs configs) =>
            (new EntityId(1), null);
        public uint? PushBackRaw(PushBack value) => 0;
        public uint? ReactionRaw(HitReaction value) => 0;
        public uint? EditRaw(TerrainEdit value) => 0;
        public bool ZonesHere => true;
        public uint ZoneDenies(EntityId actor, WorldPosition center, double radius) => 0;
        public string? Exempt(EntityId impact, int steps) => null;
        public Task<bool?> Load(WorldPosition center, double radius, TimeSpan timeout) => Task.FromResult<bool?>(true);
        public string? Keep(WorldPosition center, double radius) => null;
        public bool ArmAnswers() => false;
        Task<TerrainAnswer?> IExplosionWorld.Answer(object owner, EntityId impact, TimeSpan timeout) =>
            Task.FromResult<TerrainAnswer?>(new TerrainAnswer(0, 1));
    }
}
