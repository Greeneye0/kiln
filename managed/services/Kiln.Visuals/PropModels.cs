// SPDX-License-Identifier: MIT
// since 1.0.0: the model one placed piece (a chest, a shelf, a lamp, any prop) is drawn with. The server chooses, every
// game with Kiln draws it. Docs: docs/kiln/services/prop-model.md. Creatures have CreatureRef.Model.
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Where a placed piece's look stands in this game. Since 1.0.0.</summary>
public enum PropModelState
{
    /// <summary>Drawn with its template's own model.</summary>
    Own = 0,
    /// <summary>Another model is chosen and loading; the piece still shows the one it had.</summary>
    Loading = 1,
    /// <summary>Drawn with the chosen model.</summary>
    Chosen = 2,
    /// <summary>The chosen model can't be used here (<see cref="PropModelInfo.Reason"/> says why); the piece shows its own
    /// model.</summary>
    Refused = 3,
}

/// <summary>Display names of <see cref="PropModelState"/> values. Since 1.0.0.</summary>
public static class PropModelStates
{
    /// <summary>A readable name of <paramref name="state"/>, never null or empty.</summary>
    /// <param name="state">The state; an unknown number gives "Unknown state".</param>
    public static string DisplayName(PropModelState state) => state switch
    {
        PropModelState.Own => "Own model",
        PropModelState.Loading => "Loading",
        PropModelState.Chosen => "Chosen model",
        PropModelState.Refused => "Refused",
        _ => "Unknown state",
    };
}

/// <summary>One placed piece's look as this game has it (<see cref="PropModels.TryGet"/>). A copy: it does not change with
/// the piece. Since 1.0.0.</summary>
public readonly struct PropModelInfo
{
    private readonly string? _templateName, _reason;

    internal PropModelInfo(EntityId entity, Guid template, string templateName, GameModelRef model, GameModelRef ownModel,
        GameModelRef chosen, PropModelState state, string reason)
    {
        Entity = entity;
        Template = template;
        _templateName = templateName;
        Model = model;
        OwnModel = ownModel;
        Chosen = chosen;
        State = state;
        _reason = reason;
    }

    /// <summary>The piece.</summary>
    public EntityId Entity { get; }

    /// <summary>Its template's GUID.</summary>
    public Guid Template { get; }

    /// <summary>The template's name, "" when unknown.</summary>
    public string TemplateName => _templateName ?? "";

    /// <summary>A name to show for the piece, never null or empty.</summary>
    public string DisplayName => DisplayNames.FromDebugName(_templateName) is { Length: > 0 } n ? n : "Placed piece";

    /// <summary>The model it is drawn with now. On a dedicated server, which draws nothing: the model it tells everyone to
    /// draw.</summary>
    public GameModelRef Model { get; }

    /// <summary>Its template's own model.</summary>
    public GameModelRef OwnModel { get; }

    /// <summary>The model chosen for it, by a mod or by its looks; <see cref="GameModelRef.None"/> without one.</summary>
    public GameModelRef Chosen { get; }

    /// <summary>Where the look stands.</summary>
    public PropModelState State { get; }

    /// <summary>Why the chosen model is not used (<see cref="PropModelState.Refused"/>), "" otherwise.</summary>
    public string Reason => _reason ?? "";
}

/// <summary>A placed piece is now drawn with another model in this game. Raised on each player's game when the new model is
/// drawn (not when it was chosen), and not for a piece that only comes into view: ask <see cref="PropModels.TryGet"/> for
/// those you follow. Never raised on a dedicated server. Since 1.0.0.</summary>
public sealed class PropModelChangedEvent : KilnEvent, IEntityEvent
{
    internal PropModelChangedEvent(EntityId entity, GameModelRef before, GameModelRef now)
    {
        Entity = entity;
        Before = before;
        Now = now;
    }

    /// <summary>The piece.</summary>
    public EntityId Entity { get; }

    /// <summary>The model it was drawn with.</summary>
    public GameModelRef Before { get; }

    /// <summary>The model it is drawn with now.</summary>
    public GameModelRef Now { get; }

    /// <inheritdoc/>
    public bool Involves(EntityId entity) => !entity.IsNone && entity == Entity;
}

/// <summary>The model one placed piece is drawn with: a full and an empty shelf, a lit lamp, a sign with another picture.
/// Any placed prop, the game's own included. Only the picture changes: what the piece collides with, snaps to, holds and
/// costs, its icon and its build preview stay its own. Since 1.0.0.</summary>
public static class PropModels
{
    /// <summary>The capability that says a placed piece's model can be changed on this build.</summary>
    public const string Capability = "visuals.prop_model";

    /// <summary>Whether a placed piece's model can be changed (or, on a dedicated server, chosen for the players).</summary>
    [CapabilityGuard(Capability)]
    public static bool Available => PropModelSync.Sync.Available;

    /// <summary>Chooses the model <paramref name="piece"/> is drawn with, for every player with Kiln, also those who join or
    /// walk up later. Each mod has one choice per piece and the newest one shows. Kiln keeps the choice with the world: it is
    /// there again after a restart, as long as the mod that made it is loaded. Without the mod, without Kiln, and for players
    /// without Kiln, the piece shows its own model; the game's save knows nothing of it. Server tick thread.
    /// <para>Any model fits a piece the game draws without a skeleton (nearly all furniture). A piece that moves (a lid, a
    /// flag) takes models with the same skeleton only; another one is <see cref="PropModelState.Refused"/> and the piece keeps
    /// its own look.</para>A late call after unload does nothing.</summary>
    /// <param name="piece">The placed piece.</param>
    /// <param name="model">The model (<see cref="GameModelRef.Model(Guid)"/>, <see cref="GameModelRef.Prop"/> or
    /// <see cref="GameModelRef.Item"/>); <see cref="GameModelRef.None"/> takes the calling mod's choice back.</param>
    /// <exception cref="ArgumentException">The model names nothing in this game or is a live visual, or the entity is a
    /// player, a creature or a villager (<c>CreatureRef.Model</c> is theirs).</exception>
    /// <exception cref="KeyNotFoundException">No such entity in the server's world.</exception>
    /// <exception cref="InvalidOperationException">Not called from a mod's code or not on the server's tick thread, on a
    /// joined client, or 8192 pieces already have another model.</exception>
    /// <exception cref="KilnUnavailableException">Placed pieces' models can't be changed on this build
    /// (<see cref="Capability"/>).</exception>
    [ServerOnly, TickThreadOnly, RequiresCapability(Capability), MethodImpl(MethodImplOptions.NoInlining)]
    [System.Security.DynamicSecurityMethod]
    public static void Set(EntityId piece, GameModelRef model)
    {
        const string api = "PropModels.Set";
        if (!ModContext.TryCaller(api, Assembly.GetCallingAssembly(), out var mod)) return;  // a mod that unloaded chooses nothing
        Services.RequireTickThread(api);
        if (mod is null) throw new InvalidOperationException($"{api}: call it from mod code (a choice belongs to a mod)");
        PropModelLayers.Set(mod, piece, model);
    }

    /// <summary>The piece's look in this game, also for one nobody changed (then <see cref="PropModelInfo.Model"/> is its
    /// template's own). Works on a joined client. Tick thread.</summary>
    /// <param name="piece">The placed piece.</param>
    /// <param name="info">The look; default when false is returned.</param>
    /// <returns>False when the piece is not in this game's world, its template has no model, or placed pieces' models are off
    /// (<see cref="Available"/>), or after the calling mod unloads.</returns>
    [TickThreadOnly, RequiresCapability(Capability), MethodImpl(MethodImplOptions.NoInlining)]
    [System.Security.DynamicSecurityMethod]
    public static bool TryGet(EntityId piece, out PropModelInfo info)
    {
        info = default;
        if (!ModContext.TryCaller("PropModels.TryGet", Assembly.GetCallingAssembly(), out _)) return false;
        Services.RequireTickThread("PropModels.TryGet");
        if (!PropModelSync.Sync.TryGet(piece, out var look)) return false;
        info = new PropModelInfo(piece, look.Template, look.TemplateName, GameModelRef.Model(look.Drawn),
            GameModelRef.Model(look.Own), look.Chosen is { } chosen ? GameModelRef.Model(chosen) : GameModelRef.None,
            (PropModelState)look.State, look.Reason);
        return true;
    }
}
