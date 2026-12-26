// SPDX-License-Identifier: MIT
// NightLight and ClientNightLight: how bright the night is drawn. The holds and the channel are NightLightRelay.cs, the drawing is
// native/services/nightlight. docs/kiln/services/nightlight.md.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>
/// A night as a mod asks for it. Every strength is a factor on the game's own night: 1 is the game's, 0 is none of that light,
/// above 1 is brighter. They act at night only, weighted by the game's own fade of the moon; the day is untouched. Torches, lanterns,
/// spells and the HUD have light of their own and keep it. Since 0.2.0-dev.33.34. Experimental.
/// </summary>
public sealed record NightLightOptions
{
    /// <summary>The moon's light on the ground and the clouds.</summary>
    public float Moon { get; init; } = 1f;
    /// <summary>The moon's light in the visible sky and the sky cube.</summary>
    public float Sky { get; init; } = 1f;
    /// <summary>The sky light bounced into shade. It is already lower when <see cref="Sky"/> is, so it can stay 1.</summary>
    public float Ambient { get; init; } = 1f;
    /// <summary>The light the fog gives off by itself (a rainy or foggy night).</summary>
    public float FogGlow { get; init; } = 1f;
    /// <summary>The most the game's automatic exposure may brighten the picture at night, as an exposure factor
    /// (<see cref="NightLightEye.Exposure"/>). The default rises from 3.62 in the open to 12.4 under cover on a 1.0 client.
    /// It never takes a larger share from the exposure than the strengths take from the night's light.
    /// A limit you name applies in full, including indoors.</summary>
    public float? EyeLimit { get; init; }
    /// <summary>How long the night takes to get there, and back again when this hold ends.</summary>
    public TimeSpan Fade { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>One number for a night: 1 the game's, 0 near black. Moon, sky and fog glow take it; the bounced light follows the
    /// sky.</summary>
    public static NightLightOptions Of(float strength) => new() { Moon = strength, Sky = strength, FogGlow = strength };
}

/// <summary>What is in force, and whose it is. The values are the ones asked for; the picture eases to them over the hold's fade
/// (<see cref="ClientNightLight.Drawn"/> is what it has got to). Since 0.2.0-dev.33.34.</summary>
public sealed record NightLightState
{
    /// <summary>A hold is in force. False: the game's own night.</summary>
    public bool Held { get; init; }
    /// <summary>The moon's light on the ground and the clouds.</summary>
    public float Moon { get; init; } = 1f;
    /// <summary>The moon's light in the sky.</summary>
    public float Sky { get; init; } = 1f;
    /// <summary>The bounced sky light.</summary>
    public float Ambient { get; init; } = 1f;
    /// <summary>The fog's own light.</summary>
    public float FogGlow { get; init; } = 1f;
    /// <summary>The exposure limit the hold names; null: Kiln's default.</summary>
    public float? EyeLimit { get; init; }
    /// <summary>The id of the mod whose hold is in force; empty when none is.</summary>
    public string HeldBy { get; init; } = "";
    /// <summary>That mod's name, or "The game's night". Never null or empty.</summary>
    public string DisplayName { get; init; } = "The game's night";
    /// <summary>The hold in force is a server mod's (<see cref="NightLight"/>), not a client mod's.</summary>
    public bool FromServer { get; init; }
    /// <summary>The calling mod's own hold on the same target, in force or not; null when it has none.</summary>
    public NightLightOptions? OwnHold { get; init; }
}

/// <summary>Why this screen chose its current night exposure limit. Since 1.0.</summary>
public enum NightLightLimitSource
{
    /// <summary>No active limit, or an older client cannot report the source.</summary>
    None = 0,
    /// <summary>A mod named a limit.</summary>
    Mod = 1,
    /// <summary>Kiln adjusted the default for the sky visible above this camera.</summary>
    Sky = 2,
    /// <summary>The camera or loaded terrain was unavailable. Kiln used the outdoor limit.</summary>
    Default = 3,
}

/// <summary>The game's automatic exposure in the last picture of the world this client drew, for finding
/// <see cref="NightLightOptions.EyeLimit"/>. Since 0.2.0-dev.33.34.</summary>
public sealed record NightLightEye
{
    /// <summary>The numbers below were read during a hold or its fade, including a hold with all strengths 1.</summary>
    public bool Known { get; init; }
    /// <summary>The average picture brightness the game measured, log2.</summary>
    public float Brightness { get; init; }
    /// <summary>The exposure the game chose for it, before Kiln's limit.</summary>
    public float Exposure { get; init; }
    /// <summary>The exposure the picture was drawn with.</summary>
    public float Used { get; init; }
    /// <summary>The part of the picture that was black, 0..1. The game leaves the darkest 28 % out and counts more black than that as
    /// bright. Kiln counts it as dark in proportion to the darkening. Under cover the default leaves the game's count alone.</summary>
    public float Black { get; init; }
    /// <summary>The limit in force, where <see cref="LimitShare"/> is above 0. Kiln's default can leave the exposure above it
    /// (<see cref="NightLightOptions.EyeLimit"/>); <see cref="Used"/> is what it came to.</summary>
    public float Limit { get; init; }
    /// <summary>Why this screen chose its limit. Since 1.0.</summary>
    public NightLightLimitSource LimitSource { get; init; }
    /// <summary>The smoothed share of open sky above this camera, 0 under cover to 1 in the open.
    /// Null when no sky measurement applies. Since 1.0.</summary>
    public float? OpenSky { get; init; }
    /// <summary>0: no limit; 1: a limit applies; between them while a hold eases in or out.</summary>
    public float LimitShare { get; init; }
    /// <summary>The game's night in that picture: 0 day, 1 night; -1 when none was seen.</summary>
    public float Night { get; init; } = -1;
    /// <summary>A picture of the world went through the night light in the last second.</summary>
    public bool Drawing { get; init; }
}

/// <summary>The night light as this screen draws it now: the strengths after the fade has got this far, 1 where the game's own light is
/// drawn (nothing held, the night light off here, or not in the game's code yet). Since 0.2.0-dev.33.34.</summary>
public sealed record NightLightDrawn
{
    /// <summary>A picture of the world went through the night light in the last second. False in a menu and before the first
    /// hold.</summary>
    public bool Drawing { get; init; }
    /// <summary>How much of the game's night there was in the last picture: 0 day, 1 night; -1 when none was seen. The strengths below
    /// act by this much.</summary>
    public float Night { get; init; } = -1;
    /// <summary>The moon's light on the ground and the clouds.</summary>
    public float Moon { get; init; } = 1f;
    /// <summary>The moon's light in the sky.</summary>
    public float Sky { get; init; } = 1f;
    /// <summary>The bounced sky light.</summary>
    public float Ambient { get; init; } = 1f;
    /// <summary>The fog's own light; 1 where <see cref="ClientNightLight.FogGlowAvailable"/> is false.</summary>
    public float FogGlow { get; init; } = 1f;
}

/// <summary>
/// Server mods: how dark the night is, for everyone or for one player. Kiln clients draw it; players without Kiln see the game's
/// night. Enemies see as well as before: only what is drawn changes.
/// <code>
/// NightLight.Hold(0.25f);                                   // a dark night for everyone
/// NightLight.HoldFor(player, NightLightOptions.Of(0f));     // near black for one player
/// NightLight.ReleaseFor(player);
/// NightLight.Release();
/// </code>
/// One hold per mod and target (everyone, or one player). The newest wins and the one beneath comes back; a player's own hold goes
/// before everyone's. A mod's holds end when it unloads, a player's when they leave. Any thread. A client mod's own
/// <see cref="ClientNightLight"/> goes before these on its player's screen. Since 0.2.0-dev.33.34. Experimental.
/// </summary>
public static class NightLight
{
    /// <summary>A hold here can reach somebody: the channel to Kiln clients is open, or this game draws it itself. False in a game that
    /// joined a server (<see cref="ClientNightLight"/> is the one for its screen).</summary>
    [AnyThread]
    public static bool Available => !NightLightRelay.Joined() && (NightLightRelay.Open || ClientNightLight.Available);

    /// <summary>Holds the night at <paramref name="strength"/> for everyone (<see cref="NightLightOptions.Of"/>): 1 the game's,
    /// 0 near black.</summary>
    /// <exception cref="ArgumentException">The strength is negative or not a number.</exception>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Hold(float strength) =>
        NightLightRelay.HoldServer(EntityId.None, NightLightOptions.Of(strength), "NightLight.Hold", Assembly.GetCallingAssembly());

    /// <summary>Holds this night for everyone, in place of the calling mod's earlier hold.</summary>
    /// <exception cref="ArgumentException">A strength is negative or not a number, the exposure limit is not above 0, or the fade
    /// is negative.</exception>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Hold(NightLightOptions options) =>
        NightLightRelay.HoldServer(EntityId.None, options, "NightLight.Hold", Assembly.GetCallingAssembly());

    /// <summary>Holds this night for one player.</summary>
    /// <exception cref="ArgumentException">As <see cref="Hold(NightLightOptions)"/>, or <paramref name="player"/> is no
    /// entity.</exception>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void HoldFor(EntityId player, NightLightOptions options)
    {
        if (player.IsNone) throw new ArgumentException("no player (Hold holds for everyone)", nameof(player));
        NightLightRelay.HoldServer(player, options, "NightLight.HoldFor", Assembly.GetCallingAssembly());
    }

    /// <summary>Ends the calling mod's hold for everyone. Nothing when it has none.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Release() => NightLightRelay.ReleaseServer(EntityId.None, "NightLight.Release", Assembly.GetCallingAssembly());

    /// <summary>Ends the calling mod's hold for this player. Nothing when it has none.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void ReleaseFor(EntityId player)
    {
        if (!player.IsNone) NightLightRelay.ReleaseServer(player, "NightLight.ReleaseFor", Assembly.GetCallingAssembly());
    }

    /// <summary>What is in force for a player without a hold of their own.</summary>
    [AnyThread]
    public static NightLightState State
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        get => NightLightRelay.ServerState(EntityId.None, "NightLight.State", Assembly.GetCallingAssembly());
    }

    /// <summary>What the server's mods hold for this player. Their own client mods can still draw another night.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static NightLightState StateFor(EntityId player) => NightLightRelay.ServerState(player, "NightLight.StateFor", Assembly.GetCallingAssembly());
}

/// <summary>
/// Client mods: how dark the night is on this player's screen. It goes before what the server holds, and other players don't see it.
/// <code>
/// ClientNightLight.Hold(0.25f);
/// var eye = ClientNightLight.Eye;   // eye.Exposure on an ordinary night is what an EyeLimit is measured in
/// ClientNightLight.Release();
/// </code>
/// One hold per mod, the newest wins and the one beneath comes back; a mod's hold ends when it unloads. Any thread. Since
/// 0.2.0-dev.33.34. Experimental. The adjustment for overhead cover since 1.0 still needs a check in a running game.
/// </summary>
public static class ClientNightLight
{
    /// <summary>This game can draw it: a game client whose build Kiln has read the night light on. <see cref="Reason"/> says why
    /// not.</summary>
    [AnyThread]
    public static bool Available => NightLightNative.Read(out var s) && s.Available != 0;

    /// <summary><see cref="NightLightOptions.FogGlow"/> can be drawn too.</summary>
    [AnyThread]
    public static bool FogGlowAvailable => NightLightNative.Read(out var s) && s.FogAvailable != 0;

    /// <summary>Why something here is off; empty when nothing is.</summary>
    [AnyThread]
    public static unsafe string Reason
    {
        get
        {
            if (!NightLightNative.Read(out var s))
                return "kiln.nightlight is not here (a dedicated server draws nothing; in a game client kiln-nightlight.dll is missing or off)";
            var bytes = new ReadOnlySpan<byte>(s.Reason, 160);
            var end = bytes.IndexOf((byte)0);
            return System.Text.Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
        }
    }

    /// <summary>Holds the night at <paramref name="strength"/> on this screen: 1 the game's, 0 near black.</summary>
    /// <exception cref="ArgumentException">The strength is negative or not a number.</exception>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Hold(float strength) =>
        NightLightRelay.HoldLocal(NightLightOptions.Of(strength), "ClientNightLight.Hold", Assembly.GetCallingAssembly());

    /// <summary>Holds this night on this screen, in place of the calling mod's earlier hold.</summary>
    /// <exception cref="ArgumentException">A strength is negative or not a number, the exposure limit is not above 0, or the fade
    /// is negative.</exception>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Hold(NightLightOptions options) => NightLightRelay.HoldLocal(options, "ClientNightLight.Hold", Assembly.GetCallingAssembly());

    /// <summary>Ends the calling mod's hold. Nothing when it has none.</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void Release() => NightLightRelay.ReleaseLocal("ClientNightLight.Release", Assembly.GetCallingAssembly());

    /// <summary>What is in force on this screen: what was asked for.</summary>
    [AnyThread]
    public static NightLightState State
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
        get => NightLightRelay.LocalScreenState("ClientNightLight.State", Assembly.GetCallingAssembly());
    }

    /// <summary>What this screen draws now.</summary>
    [AnyThread]
    public static NightLightDrawn Drawn => !NightLightNative.Read(out var s)
        ? new NightLightDrawn()
        : new NightLightDrawn { Drawing = s.Drawing != 0, Night = s.Night, Moon = s.Moon, Sky = s.Sky, Ambient = s.Ambient, FogGlow = s.FogGlow };

    /// <summary>The game's automatic exposure, for finding an <see cref="NightLightOptions.EyeLimit"/>.</summary>
    [AnyThread]
    public static NightLightEye Eye
    {
        get
        {
            if (!NightLightNative.Read(out var s)) return new NightLightEye();
            return new NightLightEye
            {
                Known = s.EyeKnown != 0, Brightness = s.EyeBrightness, Exposure = s.EyeExposure, Used = s.EyeUsed, Black = s.EyeBlack,
                Limit = s.EyeLimit, LimitShare = s.EyeShare, Night = s.Night, Drawing = s.Drawing != 0,
                LimitSource = (NightLightLimitSource)s.LimitSource,
                OpenSky = s.LimitSource == (byte)NightLightLimitSource.Sky ? s.SkyPercent / 100f : null,
            };
        }
    }
}
