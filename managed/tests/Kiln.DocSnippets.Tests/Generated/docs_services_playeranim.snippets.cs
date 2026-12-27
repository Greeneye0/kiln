// Made by tools/docs-site/snippets.py from docs/kiln/services/playeranim.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_playeranim_5
{
#line 236 "docs/kiln/services/playeranim.md"
public sealed class Rodeo : Mod
{
    private readonly Dictionary<EntityId, AnimationLease> _riders = new();

    public override void OnBoot(BootContext boot)
    {
        var sway = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("sway")
        {
            BlendIn = 0.2f,
            Blend = new PlayerAnimBlend
            {
                Input = "side",
                Clips = { ["-1"] = "lean-left", ["1"] = "lean-right" },
                Nested =
                {
                    ["0"] = new PlayerAnimBlend
                    {
                        Input = "ahead",
                        Clips = { ["-1"] = "lean-back", ["0"] = "sit", ["1"] = "lean-ahead" },
                    },
                },
            },
        });
        if (sway.Status == PlayerAnimStateStatus.Refused) throw new InvalidOperationException(sway.Reason);
    }

    // On the server tick: the horse begins to buck.
    public void Begin(EntityId rider)
    {
        var pose = PlayerAnimStates.RequestPose(rider, "sway", priority: 20);
        if (pose.Lease is { } lease) _riders[rider] = lease;
        else Log.Warn($"Pose refused: {pose.Reason}");
    }

    // On the server tick, every step if you like: side and ahead from -1 to 1.
    public void Sway(EntityId rider, float side, float ahead)
    {
        if (!_riders.TryGetValue(rider, out var pose)) return;
        PlayerAnimStates.SetPoseInput(pose, "side", side);
        PlayerAnimStates.SetPoseInput(pose, "ahead", ahead);
    }

    public void End(EntityId rider)
    {
        if (_riders.Remove(rider, out var pose)) ActorAnimations.Release(pose);
    }
}
#line default
}

namespace DocSnippets.docs_services_playeranim_6
{
#line 327 "docs/kiln/services/playeranim.md"
public sealed class Thrown : Mod
{
    private readonly Dictionary<EntityId, AnimationLease> _down = new();

    public override void OnBoot(BootContext boot)
    {
        var fall = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("fall") { Clip = "thrown-off", Loop = false });
        if (fall.Status == PlayerAnimStateStatus.Refused) throw new InvalidOperationException(fall.Reason);
    }

    // On the server tick: the rider falls, and lies there with the clip's last frame.
    public void ThrowOff(EntityId rider)
    {
        if (PlayerAnimStates.RequestPose(rider, "fall", priority: 30).Lease is { } lease) _down[rider] = lease;
    }

    // On the server tick: the game's own states blend in again.
    public void GetUp(EntityId rider)
    {
        if (_down.Remove(rider, out var lease)) ActorAnimations.Release(lease);
    }
}
#line default
}

namespace DocSnippets.docs_services_playeranim_7
{
#line 387 "docs/kiln/services/playeranim.md"
public sealed class Riding : Mod
{
    public override void OnBoot(BootContext boot)
    {
        var walk = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("walk") { Clip = "walk", Sync = true });
        var carry = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("carry") { Clip = "walk-carrying", Sync = true });
        if (walk.Status == PlayerAnimStateStatus.Refused || carry.Status == PlayerAnimStateStatus.Refused)
            throw new InvalidOperationException(walk.Reason ?? carry.Reason);
    }
}
#line default
}

namespace DocSnippets.docs_services_playeranim_8
{
#line 437 "docs/kiln/services/playeranim.md"
public sealed class Bucking : Mod
{
    public override void OnBoot(BootContext boot)
    {
        var buck = BlockIds.Derive(boot.ModId, "state", "buck");
        if (!ActorAnimations.DefineTimedSequence(boot, "buck", buck, TimeSpan.FromSeconds(1.8)))
            throw new InvalidOperationException("Could not declare the buck");
        var fall = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("fall") { Clip = "thrown-off", Loop = false });
        if (fall.Status == PlayerAnimStateStatus.Refused) throw new InvalidOperationException(fall.Reason);
    }

    // On the server tick: both begin 0.15 seconds from now.
    public void Throw(EntityId horse, EntityId rider)
    {
        var start = AnimationStart.In(TimeSpan.FromSeconds(0.15));
        var buck = ActorAnimations.PlayFrom(horse, "buck", start, priority: 30);
        var fall = PlayerAnimStates.RequestPoseFrom(rider, "fall", start, priority: 30);
        if (!buck.Ok || !fall.Ok) Log.Warn($"Throw refused: {buck.Reason ?? fall.Reason}");
    }
}
#line default
}

namespace DocSnippets.docs_services_playeranim_9
{
#line 479 "docs/kiln/services/playeranim.md"
public sealed class Middle : Mod
{
    public override void OnBoot(BootContext boot)
    {
        var pose = new PlayerAnimPose("middle")
        {
            Clip = "three-seconds", From = 1, To = 2, Speed = 0.5f, Loop = false,
        };
        var result = PlayerAnimStates.DefinePlayerPose(boot, pose);
        if (result.Status == PlayerAnimStateStatus.Refused) throw new InvalidOperationException(result.Reason);
    }
}
#line default
}

namespace DocSnippets.docs_services_playeranim_10
{
#line 524 "docs/kiln/services/playeranim.md"
public sealed class Pieces : Mod
{
    public override void OnBoot(BootContext boot)
    {
        var all = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("all-moves") { Clip = "long-clip", Loop = false, BlendIn = 0.1f });
        if (all.Status == PlayerAnimStateStatus.Refused) Log.Warn($"No pieces: {all.Reason}");
    }

    public async Task Wave(EntityId player)   // server tick thread
    {
        var request = PlayerAnimStates.RequestPoseFrom(player, "all-moves", AnimationStart.Ago(TimeSpan.FromSeconds(4.13)));
        if (request.Lease is not { } lease) return;
        await Task.Delay(TimeSpan.FromSeconds(0.6));
        ActorAnimations.Release(lease);
    }
}
#line default
}
