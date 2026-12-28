// SPDX-License-Identifier: MIT
// since 0.2.0-dev.33.34: bones of a mod's own on the player character, clips for them and for the player's bones, and turns
// by code. Docs: docs/kiln/modding/character-bones.md.
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>A bone's turn, place and size by code, relative to its rest (a set's own bones) or to the game's pose (the
/// player's). A null field leaves that part alone. Since 0.2.0-dev.33.34, not yet seen in a real game.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record BoneTurn
{
    /// <summary>The turn, in the bone's own frame: added to the pose (or instead of it with <see cref="Replaces"/>). The axes are
    /// the game's, which mirror glTF's and Blender's X: a turn about the bone's X goes as it does there, one about its Y or Z
    /// the other way round.</summary>
    public Quaternion? Rotation { get; init; }
    /// <summary>A move in the parent's frame, metres, each number from -1000 to 1000. The game's axes mirror glTF's and Blender's: X points
    /// the other way.</summary>
    public Vector3? Offset { get; init; }
    /// <summary>A factor of the size, per axis, each from -1000 to 1000.</summary>
    public Vector3? Scale { get; init; }
    /// <summary>How much of it applies, 0 to 1.</summary>
    public float Weight { get; init; } = 1f;
    /// <summary>True: the turn, place and size given replace the pose's instead of being added to it.</summary>
    public bool Replaces { get; init; }

    /// <summary>A turn of <paramref name="x"/>, <paramref name="y"/> and <paramref name="z"/> degrees about the bone's own axes,
    /// added to the pose: Z first, then X, then Y. The axes are the game's (see <see cref="Rotation"/>).</summary>
    public static BoneTurn Euler(float x, float y, float z) => new()
    {
        Rotation = Quaternion.CreateFromYawPitchRoll(float.DegreesToRadians(y), float.DegreesToRadians(x), float.DegreesToRadians(z)),
    };

    /// <summary>The bone turned exactly to <paramref name="direction"/> (relative to its parent), instead of the pose's turn.</summary>
    public static BoneTurn To(Quaternion direction) => new() { Rotation = direction, Replaces = true };
}

/// <summary>How <see cref="CharacterBones.Play"/> plays a clip, where it differs from the clip's block. Since
/// 0.2.0-dev.33.34.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record BonePlayOptions
{
    /// <summary>How much of the clip applies, 0 to 1. Null: the block's.</summary>
    public float? Weight { get; init; }
    /// <summary>Seconds in and out. Null: the block's.</summary>
    public float? Fade { get; init; }
    /// <summary>Speed, 0 or more (1 is as made; 0 stands at the first picture: hold another with <see cref="Place"/>). Null: the
    /// block's.</summary>
    public float? Speed { get; init; }
    /// <summary>A place of the clip, 0 to 1, to hold it at (<see cref="CharacterBones.SetPlace"/>). Null: it runs.</summary>
    public float? Place { get; init; }
}

/// <summary>A clip a character plays (<see cref="CharacterBones.Playing"/>). Since 0.2.0-dev.33.34.</summary>
/// <param name="Clip">The clip's full name, <c>mod:clip</c>.</param>
/// <param name="Weight">How much of it applies, 0 to 1.</param>
/// <param name="Speed">Its speed, 1 as made.</param>
/// <param name="Place">Where it is held, 0 to 1. Null: it runs.</param>
/// <param name="StartedMs">When it started, by this PC's <see cref="Environment.TickCount64"/>.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record PlayingBoneClip(string Clip, float Weight, float Speed, float? Place, long StartedMs)
{
    /// <summary>The clip's name as players read it, never empty.</summary>
    public string DisplayName => BoneCatalog.FindClip(Clip)?.DisplayName ?? Clip;
}

/// <summary>Where a bone was last drawn: in the world, and relative to its parent. Since 0.2.0-dev.33.34.</summary>
/// <param name="Position">Its place in the world.</param>
/// <param name="Rotation">Its turn in the world.</param>
/// <param name="LocalPosition">Its place in its parent's frame.</param>
/// <param name="LocalRotation">Its turn in its parent's frame.</param>
/// <param name="LocalScale">Its size in its parent's frame.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public readonly record struct DrawnBone(WorldPosition Position, Quaternion Rotation, Vector3 LocalPosition, Quaternion LocalRotation,
    Vector3 LocalScale);

/// <summary>A clip started on a character: by <see cref="CharacterBones.Play"/>, a block's <c>while</c>, or (on a joined
/// client) by the server's say, also for clips that already played when this game learned of them. Raised on the server and on
/// every Kiln client, on the tick thread. Since 0.2.0-dev.33.34.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class BoneClipStartedEvent : KilnEvent, IEntityEvent
{
    internal BoneClipStartedEvent(EntityId character, string clip, string displayName)
    {
        Character = character;
        Clip = clip;
        DisplayName = displayName;
    }

    /// <summary>The character.</summary>
    public EntityId Character { get; }
    /// <summary>The clip's full name, <c>mod:clip</c>.</summary>
    public string Clip { get; }
    /// <summary>The clip's name as players read it, never empty.</summary>
    public string DisplayName { get; }
    /// <inheritdoc/>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Character;
}

/// <summary>A clip on a character was stopped or reached its end; it fades out from now, so it is still drawn for its fade. Also
/// raised when the character is gone or the clip's mod unloads, but not when the world ends. Raised on the server and on every
/// Kiln client, on the tick thread. Since 0.2.0-dev.33.34.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class BoneClipEndedEvent : KilnEvent, IEntityEvent
{
    internal BoneClipEndedEvent(EntityId character, string clip, string displayName)
    {
        Character = character;
        Clip = clip;
        DisplayName = displayName;
    }

    /// <summary>The character.</summary>
    public EntityId Character { get; }
    /// <summary>The clip's full name, <c>mod:clip</c>.</summary>
    public string Clip { get; }
    /// <summary>The clip's name as players read it, never empty.</summary>
    public string DisplayName { get; }
    /// <inheritdoc/>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Character;
}

/// <summary>The bones of the player character: the sets and clips of the loaded mods, what a character plays, and turns by code.
/// A bone's name is <c>j17</c> or <c>j17_Head</c> (as <c>kiln skeleton player</c> writes it), a group (<c>Head</c>, <c>Legs</c>,
/// <c>Body</c>, ...), or <c>mod:set/bone</c> for a bone of a set; a mod's own sets and clips may leave out <c>mod:</c>. Clips and
/// turns are never saved, and players without Kiln see the plain character. The server knows nothing of where bones are: hits and
/// collision do not change. Since 0.2.0-dev.33.34, not yet seen in a real game.</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public static class CharacterBones
{
    /// <summary>Capability row for drawing the bones of a mod's own sets.</summary>
    public const string OwnBonesCapability = "visuals.own_bones";

    /// <summary>Capability row for clips and turns on the player's own bones.</summary>
    public const string LayerCapability = "visuals.bone_layer";

    /// <summary>Tests: what <see cref="Caller"/> answers (null: the calling mod).</summary>
    internal static Func<string?>? CallerOverride;

    private static readonly ConditionalWeakTable<ModContext, object> Watched = new();

    /// <summary>The bone sets of the loaded mods. Any thread.</summary>
    public static IReadOnlyList<BoneSetInfo> Sets =>
        [.. BoneCatalog.Sets.Select(s => new BoneSetInfo(s.Full, s.Mod, s.Bones, s.Lines ?? [], s.DisplayName))];

    /// <summary>The bone clips of the loaded mods. Any thread.</summary>
    public static IReadOnlyList<BoneClipInfo> Clips =>
        [.. BoneCatalog.Clips.Select(c => new BoneClipInfo(c.Full, c.Mod, c.SetName, c.Bones, c.Seconds, c.Loop, c.DisplayName))];

    /// <summary>Starts a clip on a character for everyone who has Kiln. A clip already playing takes the new options: one that loops
    /// goes on, one with an end starts over (without a <see cref="BoneClipStartedEvent"/>, as it never ended). Joined players get
    /// a character's changes once a server step, however many calls it takes. Server, tick thread.</summary>
    /// <param name="character">A player's entity.</param>
    /// <param name="clip">The clip's full name <c>mod:clip</c>, or its name in the calling mod.</param>
    /// <param name="options">Where to differ from the clip's block.</param>
    /// <returns>False when there is no such character or clip.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A weight or place outside 0 to 1, a fade or speed below 0, or not a number.</exception>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Play(EntityId character, string clip, BonePlayOptions? options = null)
    {
        RequireServer("CharacterBones.Play");
        if (options is { } o)
        {
            Share(o.Weight, nameof(o.Weight));
            Share(o.Place, nameof(o.Place));
            NotNegative(o.Fade, nameof(o.Fade));
            NotNegative(o.Speed, nameof(o.Speed));
        }
        var assembly = Assembly.GetCallingAssembly();
        if (!ModContext.TryCaller("CharacterBones.Play", assembly, out _)) return false;  // a mod that unloaded starts nothing
        return FindClip(clip, "CharacterBones.Play", assembly) is { } c && BoneRuntime.StartClip(character, c, options);
    }

    /// <summary>Stops a clip on a character; it fades out. Server, tick thread.</summary>
    /// <param name="character">A player's entity.</param>
    /// <param name="clip">The clip's full name <c>mod:clip</c>, or its name in the calling mod.</param>
    /// <param name="fade">Seconds to fade out. Null: the clip's.</param>
    /// <returns>False when the character does not play it.</returns>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Stop(EntityId character, string clip, float? fade = null)
    {
        RequireServer("CharacterBones.Stop");
        NotNegative(fade, nameof(fade));
        return FindClip(clip, "CharacterBones.Stop", Assembly.GetCallingAssembly()) is { } c && BoneRuntime.StopClip(character, c, fade);
    }

    /// <summary>Puts a clip at a place, 0 to 1, and holds it there (starting it when it does not play): one number for everyone
    /// instead of bones. <see cref="Play"/> without a place lets it go on from there. Server, tick thread.</summary>
    /// <param name="character">A player's entity.</param>
    /// <param name="clip">The clip's full name <c>mod:clip</c>, or its name in the calling mod.</param>
    /// <param name="place">The place in the clip, 0 (its first picture) to 1 (its last).</param>
    /// <returns>False when there is no such character or clip.</returns>
    [TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool SetPlace(EntityId character, string clip, float place)
    {
        RequireServer("CharacterBones.SetPlace");
        Share(place, nameof(place));
        var assembly = Assembly.GetCallingAssembly();
        if (!ModContext.TryCaller("CharacterBones.SetPlace", assembly, out _)) return false;
        return FindClip(clip, "CharacterBones.SetPlace", assembly) is { } c && BoneRuntime.Hold(character, c, place);
    }

    /// <summary>The clips a character plays, in the order they apply (by the block's <c>order</c>, then mod and name); clips that
    /// are fading out are not listed. On the server and on Kiln clients, any thread.</summary>
    /// <param name="character">A player's entity.</param>
    public static IReadOnlyList<PlayingBoneClip> Playing(EntityId character) => BoneRuntime.PlayingOf(character);

    /// <summary>Turns a bone or group on this PC until changed, cleared, the mod unloads or the character leaves this
    /// client's world. Turns apply after clips in mod id order. On the same bone the later one wins. Client.</summary>
    /// <param name="character">A player's entity.</param>
    /// <param name="bone">A bone or group (see the class).</param>
    /// <param name="turn">What to do to it.</param>
    /// <returns>False when there is no such bone here, or the game swings it by itself.</returns>
    /// <exception cref="ArgumentException">The turn names nothing to change, or has a number that is none.</exception>
    /// <exception cref="InvalidOperationException">On a dedicated server, or outside mod code.</exception>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Set(EntityId character, string bone, BoneTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        RequireClient("CharacterBones.Set");
        var checkedTurn = Check(turn);
        var mod = Caller("CharacterBones.Set", Assembly.GetCallingAssembly());
        if (mod is null || character.IsNone || !Resolve(bone, mod, refuseSwinging: true, out var joints)) return false;
        BoneRuntime.SetTurn(character.Value, mod, joints, checkedTurn);
        return true;
    }

    /// <summary>Takes this mod's turns off a bone or group. Client.</summary>
    /// <returns>False when this mod had none there.</returns>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool Clear(EntityId character, string bone)
    {
        RequireClient("CharacterBones.Clear");
        var mod = Caller("CharacterBones.Clear", Assembly.GetCallingAssembly());
        return mod is not null && !character.IsNone && Resolve(bone, mod, refuseSwinging: false, out var joints) &&
               BoneRuntime.ClearTurn(character.Value, mod, joints);
    }

    /// <summary>Takes all of this mod's turns off a character. Client.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ClearAll(EntityId character)
    {
        RequireClient("CharacterBones.ClearAll");
        var mod = Caller("CharacterBones.ClearAll", Assembly.GetCallingAssembly());
        if (mod is not null && !character.IsNone) BoneRuntime.ClearTurns(character.Value, mod);
    }

    /// <summary>Every mod's turns on a bone (or on the bones of a group), in the order they apply. Empty without any, and on a
    /// dedicated server.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static IReadOnlyList<(string Mod, BoneTurn Turn)> Of(EntityId character, string bone)
    {
        var caller = CallerOrNull("CharacterBones.Of", Assembly.GetCallingAssembly(), bone);
        return !character.IsNone && Resolve(bone, caller, refuseSwinging: false, out var joints) ? BoneRuntime.TurnsOf(character.Value, joints) : [];
    }

    /// <summary>Where one bone of a character was drawn last on this PC. Null while it is not drawn, for a group, and on a
    /// dedicated server. Client.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static DrawnBone? Drawn(EntityId character, string bone)
    {
        var caller = CallerOrNull("CharacterBones.Drawn", Assembly.GetCallingAssembly(), bone);
        return !character.IsNone && Resolve(bone, caller, refuseSwinging: false, out var joints) && joints.Count == 1
            ? BoneRuntime.Drawn(character.Value, joints[0].Set, joints[0].Joint) : null;
    }

    // ---- names, checks, the calling mod ----

    private static void RequireServer(string api)
    {
        Services.RequireTickThread(api);
        if (!BoneRuntime.Host.IsServer)
            throw new InvalidOperationException($"{api} is server-only and cannot be called on a joined client");
    }

    private static void RequireClient(string api)
    {
        if (!BoneRuntime.Host.IsClient) throw new InvalidOperationException($"{api} is client-only and cannot be called on a dedicated server");
    }

    private static void Share(float? v, string name)
    {
        if (v is { } x && !(x is >= 0f and <= 1f)) throw new ArgumentOutOfRangeException(name, x, "a number from 0 to 1");
    }

    private static void NotNegative(float? v, string name)
    {
        if (v is { } x && !(x >= 0f && float.IsFinite(x))) throw new ArgumentOutOfRangeException(name, x, "0 or more");
    }

    /// <summary>The largest number of a turn's offset or scale native takes (kiln_bone_layer.h, KilnBoneTurnRow).</summary>
    private const int MaxNumber = 1000;

    private static BoneTurn Check(BoneTurn t)
    {
        if (t.Rotation is null && t.Offset is null && t.Scale is null)
            throw new ArgumentException("a turn says a rotation, an offset or a scale (CharacterBones.Clear takes turns off)", nameof(t));
        Share(t.Weight, nameof(t.Weight));
        // native refuses the character's whole list for one number past this, so the other mods' turns would go with it
        static bool Fits(Vector3 v) => MathF.Abs(v.X) <= MaxNumber && MathF.Abs(v.Y) <= MaxNumber && MathF.Abs(v.Z) <= MaxNumber;
        if (t.Offset is { } o && !Fits(o)) throw new ArgumentException($"each number of the offset is from -{MaxNumber} to {MaxNumber}", nameof(t));
        if (t.Scale is { } s && !Fits(s)) throw new ArgumentException($"each number of the scale is from -{MaxNumber} to {MaxNumber}", nameof(t));
        if (t.Rotation is not { } r) return t;
        var length = r.LengthSquared();
        if (!float.IsFinite(length) || length < 1e-12f) throw new ArgumentException("the rotation is no quaternion", nameof(t));
        return MathF.Abs(length - 1) < 1e-6f ? t : t with { Rotation = Quaternion.Normalize(r) };
    }

    private static BoneClipEntry? FindClip(string clip, string api, Assembly caller)
    {
        if (string.IsNullOrEmpty(clip)) return null;
        var full = clip.Contains(':') ? clip : Caller(api, caller) is { } mod ? $"{mod}:{clip}" : null;
        return full is null ? null : BoneCatalog.FindClip(full);
    }

    /// <summary>The joints a bone's name stands for: one set's bone, or the player's (set 0). <paramref name="refuseSwinging"/>: a bone
    /// the game swings by itself takes no turn (said once).</summary>
    private static bool Resolve(string bone, string? mod, bool refuseSwinging, out IReadOnlyList<(uint Set, ushort Joint)> joints)
    {
        joints = [];
        if (string.IsNullOrEmpty(bone)) return false;
        var slash = bone.IndexOf('/');
        if (slash < 0)
        {
            if (BodyBoneNames.Of(bone) is not { } body) return false;
            joints = [.. body.Select(j => (0u, (ushort)j))];
            return true;
        }
        var name = bone[..slash];
        var own = bone[(slash + 1)..];
        var full = name.Contains(':') ? name : mod is null ? null : $"{mod}:{name}";
        if (full is null || BoneCatalog.FindSet(full) is not { } set || !set.Bones.Contains(own)) return false;
        if (refuseSwinging && set.Swinging.Contains(own))
        {
            BoneRuntime.Once($"swing:{set.Full}/{own}", LogLevel.Warn, $"bones: {set.Full}/{own} swings by itself: the game moves it, and a turn does nothing");
            return false;
        }
        if (!set.Joints.TryGetValue(own, out var joint))
        {
            BoneRuntime.Once($"uncooked:{set.Full}", LogLevel.Warn, $"bones: {set.Full} is not cooked in this game, so its bones can't be turned or read (kiln cook)");
            return false;
        }
        joints = [(set.Number, (ushort)joint)];
        return true;
    }

    // The calling mod's id, its turns watched so that they end when it unloads; null when it has unloaded already (the call then
    // does nothing, said once in the log).
    private static string? Caller(string api, Assembly assembly)
    {
        if (CallerOverride?.Invoke() is { } forced) return forced;
        if (!ModContext.TryCaller(api, assembly, out var mod)) return null;
        if (mod is null) throw new InvalidOperationException($"{api}: call it from mod code (a turn and a mod's own names belong to a mod)");
        lock (Watched)
            if (!Watched.TryGetValue(mod, out _))
            {
                var id = mod.Info.Id;
                if (!mod.TryOnRetiring(() => BoneRuntime.OnModUnloaded(id))) return null;
                Watched.Add(mod, mod);
            }
        return mod.Info.Id;
    }

    // A read with a full name needs no mod; one with a set's short name asks for the caller.
    private static string? CallerOrNull(string api, Assembly assembly, string bone)
    {
        var slash = bone?.IndexOf('/') ?? -1;
        return slash < 0 || bone!.AsSpan(0, slash).Contains(':') ? null : Caller(api, assembly);
    }
}
