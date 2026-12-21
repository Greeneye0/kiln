// SPDX-License-Identifier: MIT
// CreatureRef.ControlledTarget (since 1.0; API contract section 5, every do has a get): what a creature holds through
// CreatureCommands.ControlTarget, read from the game's own ControlCombatTarget by native kiln.creatures (control_target,
// native/services/creatures/program.cpp), with the command Kiln sent and the game has not read yet.
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>
/// What a creature holds through <see cref="CreatureCommands.ControlTarget"/>, as <see cref="CreatureRef.ControlledTarget"/>
/// reads it: the target the game's <c>ControlCombatTarget</c> names now, or the command sent with ControlTarget that the
/// game's field does not show yet (<see cref="Pending"/>). A snapshot of one read. Since 1.0.
/// </summary>
public sealed record ControlledTargetInfo
{
    /// <summary>The controller: the creature that holds <see cref="Target"/>.</summary>
    public required EntityId Creature { get; init; }

    /// <summary>The held target, as ControlTarget took it. Never <see cref="EntityId.None"/> in a read: a creature that
    /// holds nothing reads as null.</summary>
    public required EntityId Target { get; init; }

    /// <summary>True when the hold is a ControlTarget the game's field does not show yet: the game reads the command in the
    /// sim step after Kiln sent it, two steps after the call. False when the game's own field holds <see cref="Target"/>.
    /// A command the game does not take (rare: on a player, the player's own attack in the same step wins) stays pending
    /// one step longer, then the game's field answers.</summary>
    public bool Pending { get; init; }

    private readonly string _name = "";

    /// <summary>The name players see for <see cref="Target"/> (its <see cref="EntityInfo.DisplayName"/> at the read), else a
    /// name made from its entity id. Never null or empty.</summary>
    public string DisplayName
    {
        get => _name.Length > 0 ? _name : DisplayNames.Derived(null, $"entity_{Target.Value:x8}");
        init => _name = value ?? "";
    }

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource { get; init; }

    // The target's name for a read: kiln.spawn's name of the entity (its template's), else one made from its id. Never throws.
    internal static (string Name, DisplayNameSource Source) NameOf(EntityId target)
    {
        try
        {
            if (Spawn.Inspect(target) is { } info) return (info.DisplayName, info.DisplayNameSource);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or SpawnException)
        {
            // kiln.spawn is off or refused: named from the id below
        }
        return (DisplayNames.Derived(null, $"entity_{target.Value:x8}"), DisplayNameSource.Derived);
    }
}

/// <summary>kiln.creatures' <c>control_target</c> row (since 1.0), appended after <c>target_forget</c>.</summary>
internal static unsafe class ControlTargetNative
{
    /// <summary>KILN_CREATURE_CT_*.</summary>
    public const uint Holds = 1, Pending = 2, Gone = 4;

    /// <summary>KilnCreatureControlTarget (16 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Out
    {
        public uint Size;
        public uint Target;
        public uint Flags;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public TargetForgetNative.Table Base;  // 0..431
        public delegate* unmanaged[Cdecl]<uint, Out*, int> ControlTarget;  // 432
    }

    /// <summary>The table with the row, or null: no kiln.creatures, or one older than 1.0.</summary>
    internal static Table* T
    {
        get
        {
            var t = (Table*)CreaturesNative.T;
            return t != null && t->Base.Base.Base.Base.Header.Size >= (uint)sizeof(Table) && t->ControlTarget != null ? t : null;
        }
    }
}
