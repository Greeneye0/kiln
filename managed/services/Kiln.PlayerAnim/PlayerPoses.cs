// SPDX-License-Identifier: MIT
// Whole-body poses of a player from code: declared in OnBoot, requested on the server tick, and the inputs a pose's blend
// is mixed by (docs/kiln/modding/animations.md, "A player's pose").
using System.Buffers;
using System.Text.Json;

namespace Kiln;

/// <summary>A whole-body pose of a player, for <see cref="PlayerAnimStates.DefinePlayerPose"/>: one clip, or a blend
/// of clips by inputs the mod sets while the pose runs; repeated, or played once and held. The code form of a <c>"kind": "pose"</c> entry of
/// <c>assets/player-states.json</c>. Since 0.2.0-dev.33.28.</summary>
/// <param name="Name">The pose's name, 1 to 64 characters without <c>/</c>, unique among the mod's player states.</param>
[AnyThread]
public sealed record PlayerAnimPose(string Name)
{
    /// <summary>A clip of this mod's cook by name, or a GUID written out. Leave it out with a <see cref="Blend"/>.</summary>
    public string? Clip { get; init; }

    /// <summary>The clips it mixes, instead of one <see cref="Clip"/>.</summary>
    public PlayerAnimBlend? Blend { get; init; }

    /// <summary>Seconds it blends in over, 0 or more (known to work up to 5). Without it 0.15; a pose with <see cref="Sync"/>
    /// has no fade without it.</summary>
    public float BlendIn { get => _blendIn ?? (Sync ? 0f : 0.15f); init => _blendIn = value; }
    private readonly float? _blendIn;

    /// <summary>Repeats the clip, as every pose did before. False: it plays once and stays at its last frame until the mod
    /// releases it (its lease stays <see cref="AnimationPlaybackStatus.Playing"/>). Such a pose is always
    /// <see cref="Timed"/>: a screen that gets the news late, a player who comes near while it lies there, or the pose coming
    /// back after a hit shows it where it is by then, never from the start again.</summary>
    public bool Loop { get; init; } = true;

    /// <summary>The server's clock says where in its clip the pose is, so every screen shows the same place. A part or a
    /// pose that plays once always uses this clock. For an ordinary loop, false, as
    /// without it: each screen begins the clip when it first sees the pose, and it begins again when the pose comes back
    /// after an action of the game's. The clip's place is exact to a millisecond, however long the server has been up; a clip
    /// that repeats for more than a day and a half without a new start begins to move in steps of 8 ms. Needs capability
    /// <c>anim.pose_numbers</c>; without it the clip stands at its first frame, or plays by itself where Kiln knew it at boot.</summary>
    public bool Timed { get; init; }

    /// <summary>Takes over the place in the stride: the pose begins as far through its clip as the pose before it was through
    /// its own. While the two are being faded, neither moves on: such a pose has no fade unless you give it a
    /// <see cref="BlendIn"/>, and one over 0.1 s is said in the log. For gaits that change while the body keeps running, put
    /// them into one pose and blend them by a number (<see cref="Blend"/>). The code form of <c>"sync": true</c>; false, as
    /// without it, the clip begins at its start. It is the pose that begins that says so, whatever it comes from: out of a game
    /// state or a pose that plays once it begins anywhere in its clip. Only for a clip that repeats at each screen's own time:
    /// with <see cref="Timed"/>, or with <see cref="Loop"/> false, the pose is refused. Since 0.2.0-dev.33.31.</summary>
    public bool Sync { get; init; }

    /// <summary>The pose is for the villagers too (<see cref="PlayerAnimState.Villagers"/>): Kiln adds it to the villagers'
    /// graph beside <c>Hit_FullBody</c>, which stands there for the player's <c>Parry_FullBody</c>. A villager plays it with
    /// a sequence: <see cref="ActorAnimations.DefineSequence"/> with the pose's GUID, then
    /// <see cref="ActorAnimations.Play"/>. The code form of <c>"villagers": true</c>. Since 0.2.0-dev.33.33.</summary>
    public bool Villagers { get; init; }

    /// <summary>Start at this second of the original clip. The default is zero. Use a larger value than
    /// <see cref="To"/> to run backwards. A part uses one clip and the server clock, including when it loops. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public float From { get; init; }

    /// <summary>Hold this picture or loop back to <see cref="From"/>. Null means the end of the clip. Seconds beyond
    /// the end give a warning and use the end. A part cannot use <see cref="Sync"/> or a blend. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public float? To { get; init; }

    /// <summary>Clip seconds per second, finite and greater than zero. One uses the cooked pace. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
    public float Speed { get; init; } = 1;

    internal bool Section => From != 0 || To.HasValue;
    internal bool Clocked => Timed || !Loop || Section;
    internal bool UsesPart => Section || (Clocked && Speed != 1);
}

/// <summary>Clips mixed by an input: at each value of the input its clip, blended in between, as in a creature's graph. A
/// value may have a blend of its own instead (<see cref="Nested"/>), so one pose follows two inputs, such as how far a
/// rider leans to the side and how far ahead. Since 0.2.0-dev.33.28.</summary>
[AnyThread]
public sealed record PlayerAnimBlend
{
    /// <summary>The input's name: one of this mod's own, set with <see cref="PlayerAnimStates.SetPoseInput"/> (a pose has two
    /// of them at most), or one the game fills, such as <c>leanYaw</c>, <c>lookPitch</c> or <c>groundSpeed</c>.</summary>
    public required string Input { get; init; }

    /// <summary>Value of the input -> the clip that plays there: a clip of this mod's cook by name, or a GUID.</summary>
    public IDictionary<string, string> Clips { get; init; } = new Dictionary<string, string>();

    /// <summary>Value of the input -> the blend that plays there, mixed by an input of its own (known to work up to 4 deep; 8 at most).</summary>
    public IDictionary<string, PlayerAnimBlend> Nested { get; init; } = new Dictionary<string, PlayerAnimBlend>();

    /// <summary>The input wraps around, as a direction does (−180 is 180).</summary>
    public bool? Circular { get; init; }

    /// <summary>The engine's smoothing of the input, 0.2 without it. −1: none, for an input that already changes smoothly.
    /// The other players' screens get a new value with each snapshot of the server's and nothing in between, so without
    /// smoothing they show small steps.</summary>
    public double? Smoothing { get; init; }
}

/// <summary>When an animation begins, on the server's clock: for a player's pose
/// (<see cref="PlayerAnimStates.RequestPoseFrom"/>) and a creature's sequence (<see cref="ActorAnimations.PlayFrom"/>). Every
/// screen counts from the same moment, whenever it hears of it. <c>default</c>: when the animation is first played, and what a
/// late call (code of a mod that already unloaded) gets from <see cref="Now"/>, <see cref="In"/> and <see cref="Ago"/>. Since
/// 0.2.0-dev.33.28.</summary>
public readonly record struct AnimationStart
{
    /// <summary>The moment, as the time since the server's world began; null: when the animation is first played.</summary>
    [AnyThread]
    public TimeSpan? At { get; init; }

    /// <summary>This server step.</summary>
    /// <exception cref="InvalidOperationException">Off the server tick, or from code no loaded mod owns.</exception>
    [ServerOnly, TickThreadOnly]
    public static AnimationStart Now => new() { At = ActorAnimations.ServerClock("AnimationStart.Now") };

    /// <summary>A while from now. Until then the animation shows its first picture. A tenth of a second or two gives the
    /// news time to reach every player, so that all of them see the beginning, and two bodies begin together on each
    /// screen.</summary>
    /// <param name="delay">From this server step on.</param>
    /// <exception cref="InvalidOperationException">Off the server tick, or from code no loaded mod owns.</exception>
    [ServerOnly, TickThreadOnly]
    public static AnimationStart In(TimeSpan delay) => FromNow("AnimationStart.In", delay.Ticks);

    /// <summary>A while ago: the animation begins that far in.</summary>
    /// <param name="played">How much of it is over by this server step.</param>
    /// <exception cref="InvalidOperationException">Off the server tick, or from code no loaded mod owns.</exception>
    [ServerOnly, TickThreadOnly]
    public static AnimationStart Ago(TimeSpan played) => FromNow("AnimationStart.Ago", -(Int128)played.Ticks);

    // Past the ends of a TimeSpan it stays at them: TimeSpan.MaxValue waits until the mod sets another start.
    private static AnimationStart FromNow(string api, Int128 ticks) =>
        new() { At = ActorAnimations.ServerClock(api) is { } now ? new TimeSpan((long)Int128.Clamp(now.Ticks + ticks, long.MinValue, long.MaxValue)) : null };
}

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

    /// <summary>Declares a pose of a player in the calling mod's OnBoot, as <see cref="DefinePose"/> does, with everything a
    /// pose can have: one clip, or clips blended by inputs the mod sets while the pose runs, repeated or played once. The mod must be installed on the
    /// server and on every client, and the clips cooked for the player's skeleton without root motion; the clips of one blend
    /// should be equally long, since they play at one pace. The answer is <see cref="PlayerAnimStateStatus.Pending"/>, or
    /// <see cref="PlayerAnimStateStatus.Refused"/> with the reason; <see cref="Find"/> after the boot says whether the pose
    /// is live. Since 0.2.0-dev.33.28.</summary>
    /// <param name="boot">What the mod's OnBoot was given.</param>
    /// <param name="pose">The pose.</param>
    /// <exception cref="ArgumentNullException">An argument or one of its texts is null.</exception>
    /// <exception cref="ArgumentException">The name is empty, longer than 64 characters or has a <c>/</c>, or
    /// <see cref="PlayerAnimPose.BlendIn"/> is negative or any time or speed is not finite.</exception>
    [BootThreadOnly]
    public static PlayerAnimDefineResult DefinePlayerPose(BootContext boot, PlayerAnimPose pose)
    {
        ArgumentNullException.ThrowIfNull(boot);
        ArgumentNullException.ThrowIfNull(pose);
        Validate(new PlayerAnimState(pose.Name, pose.Clip is null or "" ? "-" : pose.Clip, PoseLike) { BlendIn = pose.BlendIn });
        if (!float.IsFinite(pose.From) || (pose.To is { } end && !float.IsFinite(end)) || !float.IsFinite(pose.Speed))
            throw new ArgumentOutOfRangeException(nameof(pose), "From, To and Speed must be finite.");
        var guid = GuidOf(boot.ModId, pose.Name);
        PlayerAnimDefineResult Result(PlayerAnimStateStatus status, string reason) => new(boot.ModId, pose.Name, guid, IdOf(guid), status, reason);
        if (boot != BootFrame.Current || !boot.Open || !boot.BootOn)
            return Result(PlayerAnimStateStatus.Refused, "declare player poses inside this mod's OnBoot");
        var table = PlayerAnimNative.Get();
        if (!PlayerAnimNative.HasRuntime(table) || ((pose.Blend is not null || pose.Clocked) && !PlayerAnimNative.HasPoses(table)))
            return Result(PlayerAnimStateStatus.Refused, "the player animation runtime is unavailable");
        if (pose.From < 0 || pose.To < 0 || pose.To == pose.From)
            return Result(PlayerAnimStateStatus.Refused, "From and To must be different, nonnegative seconds in the clip");
        if (pose.Speed <= 0)
            return Result(PlayerAnimStateStatus.Refused, "the graph stops at zero or negative speed. Use a positive Speed and From after To to play backwards");
        if (pose.UsesPart && pose.Sync)
            return Result(PlayerAnimStateStatus.Refused, "a part takes its position from the server clock, so it cannot also take the previous stride with Sync");
        if (pose.UsesPart && pose.Blend is not null)
            return Result(PlayerAnimStateStatus.Refused, "choose a single clip for a part or a timed speed. A blend has one share for clips of different lengths");
        if (pose.Blend is not null && pose.Clip is not null) return Result(PlayerAnimStateStatus.Refused, "a pose has a clip or a blend, not both");
        if (pose.Blend is null && string.IsNullOrEmpty(pose.Clip)) return Result(PlayerAnimStateStatus.Refused, "a pose needs a clip or a blend");
        if (pose.Blend is not null && Wrong(pose.Blend, "blend", 1) is { } wrong) return Result(PlayerAnimStateStatus.Refused, wrong);
        var (rc, report) = CallDefine(table, PoseJson(boot.ModId, boot.Generation, pose));
        if (rc == PlayerAnimNative.Ok) return Result(PlayerAnimStateStatus.Pending, StagedForMerge);
        var (_, reason) = ReportEntry(report, pose.Name);
        return Result(PlayerAnimStateStatus.Refused, string.IsNullOrEmpty(reason) ? $"the boot authoring phase refused the pose ({rc})" : reason);
    }

    private const string PoseLike = "SM_Main/Parry_FullBody";

    private const int BlendDepth = 8; // kBlendDepthMost of the native side: the game's pose stack has a fixed end

    // What the JSON for the native side cannot carry; the native side checks the rest. The depth also ends a blend that holds itself.
    private static string? Wrong(PlayerAnimBlend? blend, string at, int depth)
    {
        if (depth > BlendDepth)
            return $"{at}: blends go {BlendDepth} deep at most: each one more takes room in the game's fixed pose stack, and the game does not check its end";
        if (blend is not { Clips: { } clips, Nested: { } nested }) return $"{at}: a blend, its Clips or its Nested is null";
        if (blend.Smoothing is { } smoothing && !double.IsFinite(smoothing)) return $"{at}: smoothing: -1 (none) or more, and finite at game precision";
        foreach (var (value, inner) in nested)
            if (clips.ContainsKey(value)) return $"{at}: \"{value}\" has a clip and a blend";
            else if (Wrong(inner, $"{at} {value}", depth + 1) is { } deeper) return deeper;
        return null;
    }

    /// <summary>The table's define_json input for a pose: {"mod", "generation", "name", "pose": {...}}, as player-states.json writes it.</summary>
    internal static byte[] PoseJson(string mod, ulong generation, PlayerAnimPose pose)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("mod", mod);
            w.WriteNumber("generation", generation);
            w.WriteString("name", pose.Name);
            w.WriteStartObject("pose");
            if (pose.Blend is { } blend) Write(w, blend);
            else w.WriteString("clip", pose.Clip);
            w.WriteString("like", PoseLike);
            w.WriteString("kind", "pose");
            w.WriteNumber("blendIn", pose.BlendIn);
            if (!pose.Loop) w.WriteBoolean("loop", false);
            if (pose.Timed || (pose.Section && pose.Loop)) w.WriteBoolean("timed", true);
            if (pose.UsesPart)
            {
                w.WriteStartObject("part");
                w.WriteNumber("from", pose.From);
                if (pose.To is { } end) w.WriteNumber("to", end);
                w.WriteNumber("speed", pose.Speed);
                w.WriteEndObject();
            }
            else if (pose.Speed != 1) w.WriteNumber("speed", pose.Speed);
            if (pose.Sync) w.WriteBoolean("sync", true);
            if (pose.Villagers) w.WriteBoolean("villagers", true);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();

        static void Write(Utf8JsonWriter w, PlayerAnimBlend blend)
        {
            w.WriteStartObject("blend");
            w.WriteString("input", blend.Input);
            w.WriteStartObject("clips");
            foreach (var (value, clip) in blend.Clips) w.WriteString(value, clip);
            foreach (var (value, inner) in blend.Nested)
            {
                w.WriteStartObject(value);
                Write(w, inner);
                w.WriteEndObject();
            }
            w.WriteEndObject();
            if (blend.Circular is { } circular) w.WriteBoolean("circular", circular);
            if (blend.Smoothing is { } smoothing) w.WriteNumber("smoothing", smoothing);
            w.WriteEndObject();
        }
    }

    /// <summary>Requests a pose from this mod's live player graph. Higher priority wins, with the first request winning
    /// ties. While still requested, the pose can resume when a native action ends. Release the returned lease on exit. A late call (code of a mod that
    /// already unloaded: its own thread, a timer or an await that resumed after it) requests nothing and is refused (the mod
    /// has unloaded).</summary>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationRequest RequestPose(EntityId player, string name, int priority = 0) =>
        ActorAnimations.RequestPose(player, name, priority);

    /// <summary>Requests a pose as <see cref="RequestPose"/> does, beginning at a moment of the server's clock: some seconds
    /// in (<see cref="AnimationStart.Ago"/>), or in a moment (<see cref="AnimationStart.In"/>). Everybody sees it where it is
    /// by then, also a player who comes near later. The pose must use <see cref="PlayerAnimPose.Timed"/>, play once or use a part.
    /// A late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it) requests
    /// nothing and is refused (the mod has unloaded). Since 0.2.0-dev.33.28.</summary>
    /// <param name="player">The player.</param>
    /// <param name="name">The pose's name in this mod.</param>
    /// <param name="start">When it begins, or began.</param>
    /// <param name="priority">As for <see cref="RequestPose"/>.</param>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationRequest RequestPoseFrom(EntityId player, string name, AnimationStart start, int priority = 0) =>
        ActorAnimations.RequestPose(player, name, priority, start);

    /// <summary>Sets an input of a requested pose's blend (<see cref="PlayerAnimBlend.Input"/>), drawn on every client from the
    /// next server step on. Set it as often as you like, every step too: the pose goes on, nothing starts again. An input
    /// starts at 0, keeps its value while the pose waits, and is given again when the pose comes back after an action of the
    /// game's. It ends with the pose. The player it belongs to sees it one trip to the server later, like the pose itself:
    /// good for what the server decides (a horse that bucks), too late on a distant server for a lean by the player's own
    /// keys. A late call (code of a mod that already unloaded: its own thread, a timer or an await that resumed after it) sets
    /// nothing and returns false. Since 0.2.0-dev.33.28.</summary>
    /// <param name="lease">The lease <see cref="RequestPose"/> gave.</param>
    /// <param name="input">The input's name, as the pose's blend writes it.</param>
    /// <param name="value">A finite number. Beyond the outermost clips of the blend it stays at those.</param>
    /// <returns>False when nothing was set: the lease is not the calling mod's pose or is over, <paramref name="value"/> is not
    /// finite, or a pose's own inputs are off on this build (capability <c>anim.pose_numbers</c> says why; the pose then plays
    /// with each at 0).</returns>
    /// <exception cref="ArgumentException">The pose's blend has no input of the mod's own with that name.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static bool SetPoseInput(AnimationLease lease, string input, float value) => ActorAnimations.SetPoseInput(lease, input, value);

    /// <summary>What <see cref="SetPoseInput"/> set last, 0 before that. Null when the lease is not the calling mod's pose or
    /// is over, its blend has no such input, or the call is a late one (code of a mod that already unloaded). Since 0.2.0-dev.33.28.</summary>
    /// <param name="lease">The lease <see cref="RequestPose"/> gave.</param>
    /// <param name="input">The input's name.</param>
    [ServerOnly]
    [TickThreadOnly]
    public static float? PoseInputOf(AnimationLease lease, string input) => ActorAnimations.PoseInputOf(lease, input);
}

public static unsafe partial class ActorAnimations
{
    // The server's clock in this step; null for a late call and on a native side that cannot say.
    internal static TimeSpan? ServerClock(string api)
    {
        if (LiveCaller(api) is null) return null;
        return ServerClock();
    }

    private static TimeSpan? ServerClock()
    {
        var table = PlayerAnimNative.Get();
        long now;
        return PlayerAnimNative.HasPoses(table) && table->Clock(&now) == 0 ? TimeSpan.FromTicks(now / TimeSpan.NanosecondsPerTick) : null;
    }

    internal static AnimationRequest RequestPose(EntityId player, string name, int priority, AnimationStart? start = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (LiveCaller(start is null ? "PlayerAnimStates.RequestPose" : "PlayerAnimStates.RequestPoseFrom") is not { } owner) return new(null, LateReason);
        if (!player.IsPlayer) return new(null, "a player pose needs a player");
        var state = PlayerAnimStates.Find(owner.Info.Id, name);
        if (state is null) return new(null, "the pose is absent from this boot generation");
        if (state.Kind != PlayerAnimStateKind.Pose || state.Status != PlayerAnimStateStatus.Live)
            return new(null, string.IsNullOrEmpty(state.Reason) ? "the state is not a live full-body pose" : state.Reason);
        var inputs = PoseInputs.Of(owner.Info.Id, name);
        if (start is { } from)
        {
            if (inputs is not { Timed: true }) return new(null, NoStart);
            if (from.At is { } at) inputs.BeginAt(at);
        }
        return Play(owner, player, PlayerAnimStates.GuidOf(owner.Info.Id, "player-pose/" + name), priority, resume: true, inputs);
    }

    private const string NoStart = "the pose has no start on the server's clock: declare it with Timed, with Loop = false or with a part of its clip";

    /// <summary>Moves a requested animation to another start while it plays: on, back, or once more from its first picture
    /// (<see cref="AnimationStart.Now"/>). Every screen follows with its next news from the server. A late call (code of a mod
    /// that already unloaded: its own thread, a timer or an await that resumed after it) sets nothing and returns false. Since
    /// 0.2.0-dev.33.28.</summary>
    /// <param name="lease">The lease of a pose on the server's clock (<see cref="PlayerAnimPose.Timed"/>, or one that plays
    /// once), or of a sequence declared with <see cref="DefineTimedSequence"/>.</param>
    /// <param name="start">When it begins, or began; <c>default</c>: now.</param>
    /// <returns>False when nothing was set: the lease is not the calling mod's or is over, it is not a sequence's, or
    /// the numbers of a mod's own are off on this build (capability <c>anim.pose_numbers</c>).</returns>
    /// <exception cref="ArgumentException">The animation has no start on the server's clock.</exception>
    [ServerOnly]
    [TickThreadOnly]
    public static bool SetStart(AnimationLease lease, AnimationStart start)
    {
        if (!TryOwn("ActorAnimations.SetStart", lease, out var request) || request.Sequence == 0) return false;
        if (request.Inputs is not { Timed: true } inputs) throw new ArgumentException(request.Resume ? NoStart : NoSequenceStart, nameof(lease));
        if (inputs.Off || (start.At ?? ServerClock()) is not { } at) return false;
        inputs.BeginAt(at);
        SendNow(request);
        return !inputs.Off;
    }

    /// <summary>When a requested animation begins or began. Its <see cref="AnimationStart.At"/> is null until it is first
    /// played, if none was given. Null when the lease is not the calling mod's or is over, or the animation has no start on
    /// the server's clock; null for a late call (code of a mod that already unloaded) too. Since 0.2.0-dev.33.28.</summary>
    /// <param name="lease">The lease its request gave.</param>
    [ServerOnly]
    [TickThreadOnly]
    public static AnimationStart? StartOf(AnimationLease lease) =>
        TryOwn("ActorAnimations.StartOf", lease, out var request) && request.Inputs is { Timed: true } inputs
            ? new() { At = inputs.Start is { } at ? TimeSpan.FromTicks(at / TimeSpan.NanosecondsPerTick) : null } : null;

    internal static bool SetPoseInput(AnimationLease lease, string input, float value)
    {
        ArgumentException.ThrowIfNullOrEmpty(input);
        if (!TryOwn("PlayerAnimStates.SetPoseInput", lease, out var request) || !float.IsFinite(value)) return false;
        var at = request.Inputs?.IndexOf(request.Owner, input) ?? -1;
        if (at < 0) throw new ArgumentException($"this pose's blend has no input \"{input}\" of the mod's own", nameof(input));
        var inputs = request.Inputs!;
        if (inputs.Off) return false;
        if (inputs.Any && inputs.Values[at] == value) return true;
        inputs.Values[at] = value;
        inputs.Any = inputs.Changed = true;
        SendNow(request);
        return !inputs.Off;
    }

    // For a mod that sets something in its own Pre handler, after this service's step.
    private static void SendNow(Request request)
    {
        if (Layers.TryGetValue(request.LayerKey, out var layers) && layers.Sequence?.Request == request) SendPoseInputs(PlayerAnimNative.Get(), layers);
    }

    internal static float? PoseInputOf(AnimationLease lease, string input)
    {
        ArgumentException.ThrowIfNullOrEmpty(input);
        if (!TryOwn("PlayerAnimStates.PoseInputOf", lease, out var request) || request.Inputs is not { } inputs) return null;
        var at = inputs.IndexOf(request.Owner, input);
        return at < 0 ? null : inputs.Values[at];
    }

    // The inputs of the pose that plays or was just asked for: once for each ticket, then when one changed.
    private static void SendPoseInputs(PlayerAnimNative.Table* table, ActorLayers layers)
    {
        if (layers.Sequence is not { Request.Inputs: { Any: true, Off: false } inputs } active) return;
        // Until the actor has played it, a pose begins with the ticket that will; after that it goes on from there.
        if (!inputs.Fixed) inputs.Start = active.Ticket.Time;
        inputs.Fixed |= active.Seen;
        if ((active.HasInputs && !inputs.Changed) || !PlayerAnimNative.HasPoses(table)) return;
        var numbers = stackalloc PlayerAnimNative.Number[PlayerAnimNative.MaximumPoseNumbers];
        uint count = 0;
        if (inputs.Timed) numbers[count++] = new(PlayerAnimNative.StartNumber, inputs.Start!.Value / 1e9);
        for (var i = 0; i < inputs.Ids.Length; i++) numbers[count++] = new(inputs.Ids[i], inputs.Values[i]);
        var target = layers.Target;
        var ticket = active.Ticket;
        var rc = table->PoseNumbers(&target, &ticket, numbers, count);
        if (rc == StaleTarget && TryRefreshTarget(table, layers, ref target, ref rc))
            rc = table->PoseNumbers(&target, &ticket, numbers, count);
        if (Retry(rc) || rc is StaleTarget or 4) return; // the next step tries again; 4: from inside a world program
        active.HasInputs = true;
        inputs.Changed = false;
        inputs.Off = rc == PlayerAnimNative.Unavailable;
    }

    private sealed class PoseInputs(uint[] ids, bool timed)
    {
        public readonly uint[] Ids = ids;
        public readonly float[] Values = new float[ids.Length];
        public readonly bool Timed = timed;
        public bool Any = timed, Changed, Off;
        public long? Start;  // nanoseconds of the server's clock, as a ticket's Time
        public bool Fixed;   // the mod gave the start, or the actor has played it

        // A TimeSpan reaches a hundred times further than nanoseconds do: beyond them it stays at the last one.
        public void BeginAt(TimeSpan at) =>
            (Start, Fixed, Changed) = ((long)Int128.Clamp((Int128)at.Ticks * TimeSpan.NanosecondsPerTick, long.MinValue, long.MaxValue), true, true);

        public int IndexOf(ModContext owner, string input) =>
            Array.IndexOf(Ids, PlayerAnimStates.IdOf(PlayerAnimStates.Derive(owner.Info.Id, "input", input)));

        // What the live pose reads; null for a repeated pose of one clip and on an older native side.
        public static PoseInputs? Of(string mod, string pose)
        {
            var table = PlayerAnimNative.Get();
            if (!PlayerAnimNative.HasPoses(table)) return null;
            PlayerAnimNative.PoseInfo info = new() { Size = (uint)sizeof(PlayerAnimNative.PoseInfo) };
            var m = System.Text.Encoding.UTF8.GetBytes(mod);
            var n = System.Text.Encoding.UTF8.GetBytes(pose);
            int rc;
            fixed (byte* pm = m)
            fixed (byte* pn = n)
                rc = table->PoseInfo(new NativeStr { Ptr = pm, Len = (nuint)m.Length }, new NativeStr { Ptr = pn, Len = (nuint)n.Length }, &info);
            if (rc != 0 || (info.Count == 0 && info.Start == 0)) return null;
            return new(new ReadOnlySpan<uint>(info.Numbers, (int)Math.Min(info.Count, (uint)PlayerAnimNative.MaximumPoseNumbers - 1)).ToArray(), info.Start != 0);
        }
    }
}
