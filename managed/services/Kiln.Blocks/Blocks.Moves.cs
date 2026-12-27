// SPDX-License-Identifier: MIT
// Blocks' face for a weapon's moves with follow-ups: Items/MoveFollowUps.cs, Items/MoveApplications.cs. docs/kiln/modding/item-blocks.md, "Follow-ups".
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

public static partial class Blocks
{
    /// <summary>Where a weapon's moves with follow-ups are: waiting for the game's data, applied, refused (and why), or removed with the mod.
    /// A snapshot: it does not change; ask again, or subscribe to <see cref="WeaponMovesApplicationChangedEvent"/>. A weapon with follow-ups applies all
    /// its moves as a generation. A verified rollback keeps the previous generation; an unverifiable rollback revokes the mod's layers.
    /// See <see cref="MoveApplicationResult.Reason"/> and <see cref="MoveApplicationResult.AppliedGeneration"/> for the outcome.</summary>
    /// <exception cref="ArgumentException">The handle is another mod's, is not the block the mod has under that name now (a reload made a new one, or it was left out), or its moves have no follow-ups.</exception>
    /// <exception cref="KilnUnavailableException"><c>blocks.move_followups</c> is off here.</exception>
    [AnyThread, RequiresCapability("blocks.move_followups")]
    public static MoveApplicationResult MovesStatus(BlockHandle<WeaponBlock> weapon)
    {
        ArgumentNullException.ThrowIfNull(weapon);
        BlockCapabilities.RequireFollowUps(query: true);
        if (BlocksBridge.CallerModId is { } caller && caller != weapon.Mod)
            throw new ArgumentException($"{weapon} is a block of {weapon.Mod}: a mod asks for the status of its own weapons", nameof(weapon));
        if (weapon.LeftOut != null) throw new ArgumentException(LeftOutBlocks.Gone(weapon), nameof(weapon));
        if (!Mods_.TryGetValue(weapon.Mod, out var mod) || !mod.Handles.TryGetValue(weapon.Name, out var live) || !ReferenceEquals(live, weapon))
            throw new ArgumentException($"{weapon} is not the block {weapon.Mod} has under that name now (the mod reloaded, or the handle was not made by Blocks.Define)", nameof(weapon));
        return MoveApplications.Status(weapon.Mod, weapon.Name)
            ?? throw new ArgumentException($"{weapon}: its moves have no followUps, so they are not applied as a generation and have no status", nameof(weapon));
    }

    /// <summary>For Kiln's own lab: the next <paramref name="count"/> sequence clones a routed weapon stages are refused as if kiln.gamedata had refused them.</summary>
    [Experimental("KILNX001", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void LabRefuseMoveClones(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        MoveApplications.RefuseDefines = count;
    }

    /// <summary>For Kiln's own lab: the next <paramref name="count"/> documents a routed weapon writes (a new generation's, or an applied one's written
    /// again after a content application) are applied and then reported refused, as if kiln.content had refused a rule in them; the content
    /// transaction takes back what they wrote.</summary>
    [Experimental("KILNX001", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void LabFailMoveWrites(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        MoveApplications.FailWrites = count;
    }

    /// <summary>For Kiln's own lab: plans and applies a routed weapon's moves again now, as a content application would. False: the weapon has no follow-ups.</summary>
    [Experimental("KILNX001", UrlFormat = "https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/analyzers.md#kilnx001")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    [TickThreadOnly]
    public static bool LabRetryMoves(BlockHandle<WeaponBlock> weapon)
    {
        ArgumentNullException.ThrowIfNull(weapon);
        return MoveApplications.Retry(weapon.Mod, weapon.Name, text => BlocksBridge.Log(LogLevel.Error, $"blocks: {weapon.Mod}: {text}"));
    }
}
