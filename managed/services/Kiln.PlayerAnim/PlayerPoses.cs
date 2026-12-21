// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

public static unsafe partial class PlayerAnimStates
{
    /// <summary>Declares a looping full-body player pose in the calling mod's OnBoot. The mod must be installed on the
    /// server and every client. The clip must be cooked for the player skeleton without root motion.
    /// Inspect the served state and its reason with Find after boot.</summary>
    [BootThreadOnly]
    public static PlayerAnimDefineResult DefinePose(BootContext boot, string name, string clip, float blendIn = 0.15f)
    {
        ArgumentNullException.ThrowIfNull(boot);
        var state = new PlayerAnimState(name, clip, "SM_Main/Parry_FullBody") { BlendIn = blendIn, Loop = true };
        Validate(state);
        var guid = GuidOf(boot.ModId, name);
        var id = IdOf(guid);
        if (boot != BootFrame.Current || !boot.Open || !boot.BootOn)
            return new(boot.ModId, name, guid, id, PlayerAnimStateStatus.Refused, "declare player poses inside this mod's OnBoot");
        var table = PlayerAnimNative.Get();
        if (!PlayerAnimNative.HasRuntime(table))
            return new(boot.ModId, name, guid, id, PlayerAnimStateStatus.Refused, "the player animation runtime is unavailable");
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            mod = boot.ModId, generation = boot.Generation, name,
            pose = new { clip, like = state.Like, kind = "pose", blendIn },
        });
        int rc;
        fixed (byte* p = json)
            rc = table->DefineJson(new NativeStr { Ptr = p, Len = (nuint)json.Length }, null, 0, null);
        return new(boot.ModId, name, guid, id, rc == 0 ? PlayerAnimStateStatus.Pending : PlayerAnimStateStatus.Refused,
            rc == 0 ? "staged for this boot's graph merge" : $"the boot authoring phase refused the pose ({rc})");
    }

    /// <summary>Requests a pose from this mod's live player graph. Higher priority wins, with the first request winning
    /// ties. While still requested, the pose can resume when a native action ends. Release the returned lease on exit. A late call (code of a mod that
    /// already unloaded: its own thread, a timer or an await that resumed after it) requests nothing and is refused (the mod
    /// has unloaded).</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationRequest RequestPose(EntityId player, string name, int priority = 0) =>
        ActorAnimations.RequestPose(player, name, priority);
}

public static unsafe partial class ActorAnimations
{
    internal static AnimationRequest RequestPose(EntityId player, string name, int priority)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (LiveCaller("PlayerAnimStates.RequestPose") is not { } owner) return new(null, LateReason);
        if (!player.IsPlayer) return new(null, "a player pose needs a player");
        var state = PlayerAnimStates.Find(owner.Info.Id, name);
        if (state is null) return new(null, "the pose is absent from this boot generation");
        if (state.Kind != PlayerAnimStateKind.Pose || state.Status != PlayerAnimStateStatus.Live)
            return new(null, string.IsNullOrEmpty(state.Reason) ? "the state is not a live full-body pose" : state.Reason);
        return Play(owner, player, PlayerAnimStates.GuidOf(owner.Info.Id, "player-pose/" + name), priority, resume: true);
    }
}
