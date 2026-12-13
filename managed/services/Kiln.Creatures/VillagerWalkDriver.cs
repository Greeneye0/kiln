// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>The enemy brain's temporary walk. ReleaseOwner removes this request even while the brain is waiting
/// to start. The hold's own home layer is underneath ours and becomes effective again on release.</summary>
internal static unsafe class VillagerWalkDriver
{
    internal static bool WorkerHere
    {
        get
        {
            var t = CreaturesNative.T;
            return t != null && t->Header.Size >= (uint)sizeof(CreaturesNative.Table) &&
                t->SendNpcCommand != null && t->AiGet != null && t->AiSet != null && t->ReleaseOwner != null;
        }
    }

    internal static bool FighterHere
    {
        get
        {
            var t = CreaturesNative.T;
            return VillagerPostNative.Here && t != null && t->Inspect != null && t->TemplateGet != null &&
                t->AiSwitchGet != null && t->Get != null && t->Set != null && t->AiSet != null && t->ReleaseOwner != null;
        }
    }

    private static WorldPosition Post(VillagerWalk walk) => walk.Order is VillagerFightOrder.Hold h
        ? h.Post : ((VillagerFightOrder.Watch)walk.Order!).Post;

    private static bool ExpectedHome(VillagerWalk walk, WorldPosition home) =>
        home.DistanceTo(Post(walk)) <= 0.05 || (walk.Sent && home.DistanceTo(walk.Target) <= 0.05);

    internal static bool CanSteer(VillagerWalk walk)
    {
        var e = walk.Villager.Entity;
        if (!FighterHere || !Villagers.Holds.SkipsWorker(e) || Guarding.Orders.ContainsKey(e)) return false;
        var c = new CreatureRef(e, GameVillagerCombat.Owner);
        return c.Inspect() is { HasAi: true, Dead: false } i && i.Target.IsNone && c.AiEnabled && ExpectedHome(walk, i.Home) &&
            AllowsReturn(i.State, i.Guard, (i.TemplateFeatures | i.EnabledFeatures) & ~i.DisabledFeatures);
    }

    internal static bool AllowsReturn(EnemyState state, EntityId guard, EnemyFeatures features)
    {
        const EnemyFeatures required = EnemyFeatures.Move | EnemyFeatures.ReturnHome;
        // These are the only states where the native update can consume a return.
        // Queuing behind another task would let it start later without a fresh decision.
        return state is (EnemyState.Idle or EnemyState.WaitAtHome or EnemyState.ReturnHome) &&
            guard.IsNone && (features & required) == required;
    }

    internal static bool Queue(VillagerWalk walk)
    {
        var e = walk.Villager.Entity;
        var owner = walk.NativeOwner.Native;
        var t = CreaturesNative.T;
        if (!FighterHere) return false;
        if (!walk.Sent)
        {
            // Put the current home on the stack unchanged. ReturnHome subsequently writes the destination
            // directly to the component. Popping this layer restores the winning order, even during combat.
            var home = new CreaturesNative.Value();
            if (t->Get(e.Value, CreaturesNative.Home, 0, &home) != CreaturesNative.Ok ||
                !ExpectedHome(walk, new WorldPosition(home.Vec.X, home.Vec.Y, home.Vec.Z)) ||
                t->Set(owner, e.Value, CreaturesNative.Home, 0, &home) != CreaturesNative.Ok) return false;
            // ReturnHome copies the template radius every update. Leave room for the grid endpoint
            // to differ from the requested position. The final decision always uses real 3D distance.
            var component = new CreaturesNative.Utf8("Enemy01BehaviorState");
            var path = new CreaturesNative.Utf8("homeZoneSetup.radius");
            var radius = Math.Min(GameVillagerCombat.PostArriveRadius, walk.ArriveRadius * 0.75);
            var value = new CreaturesNative.Utf8(radius.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            fixed (byte* a = component.Bytes)
            fixed (byte* b = path.Bytes)
            fixed (byte* v = value.Bytes)
                if (t->AiSet(owner, e.Value, component.Str(a), path.Str(b), value.Str(v)) != CreaturesNative.Ok) return false;
        }
        return VillagerPostNative.ReturnToPost(owner, e, walk.Target);
    }

    internal static bool ShouldStop(EnemyState state, WorldPosition home, WorldPosition target, WorldPosition post) =>
        state == EnemyState.ReturnHome && home.DistanceTo(target) <= 0.05 && home.DistanceTo(post) > 0.05;

    internal static void Release(VillagerWalk walk, bool sameOrder)
    {
        var t = CreaturesNative.T;
        if (t == null || t->ReleaseOwner == null) return;
        var owner = walk.NativeOwner.Native;
        try
        {
            // A null post ends ANY return toward the current home, including the game's own walk after a fight.
            // Only stop our active destination. A pending request only needs ReleaseOwner.
            var e = walk.Villager.Entity;
            if (sameOrder && walk.Sent && FighterHere && new CreatureRef(e, walk.NativeOwner).Inspect() is { } info &&
                ShouldStop(info.State, info.Home, walk.Target, Post(walk)))
                VillagerPostNative.Clear(owner, e);
        }
        finally { t->ReleaseOwner(owner); }
    }
}
