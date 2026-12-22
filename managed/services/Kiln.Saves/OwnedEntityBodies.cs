// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>Declares the world body of an owned definition and the upright bounds it occupies at yaw zero.</summary>
/// <param name="Id">This mod's namespaced definition ID.</param>
/// <param name="Template">The body's Kiln spawn template.</param>
/// <param name="PayloadVersion">The owned payload version this definition supports.</param>
/// <param name="HalfWidth">The body's X half extent in metres.</param>
/// <param name="HalfDepth">The body's Z half extent in metres.</param>
/// <param name="Height">The body's height above the feet in metres.</param>
public sealed record OwnedEntityBodyDefinition(string Id, TemplateInfo Template, uint PayloadVersion,
    double HalfWidth, double HalfDepth, double Height)
{
    /// <summary>The template's name for players.</summary>
    public string DisplayName => Template?.DisplayName ?? DisplayNames.Derived(Id, "Owned entity");
}

/// <summary>The current result of an owned-body restore request.</summary>
/// <param name="Body">The live generation of this record, or <see cref="EntityRef.None"/> when no body was published.</param>
/// <param name="Reason">The reason a body could not be published.</param>
public readonly record struct OwnedEntityRestoreResult(EntityRef Body, string? Reason) : IKilnResult
{
    /// <summary>True when the record has a live binding now.</summary>
    public bool Ok => !Body.IsNone && Body.HasSerial;
}

public static partial class OwnedEntityRecords
{
    /// <summary>Registers a body's template and bounds for this mod load. A record can request this body while the
    /// character is online and the loaded definition supports its payload version. A late call (the calling mod has
    /// unloaded: its thread, timer or await) registers nothing (since 1.0). Code Kiln runs for the mod as it unloads gets
    /// the checks (the tick thread, the definition, an ID already registered) and their throws, then registers nothing
    /// (since 1.0).</summary>
    /// <seealso cref="Body"/>
    /// <seealso cref="Bodies"/>
    [ServerOnly, TickThreadOnly]
    public static void DefineBody(OwnedEntityBodyDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        // the retired instance's own call (Kiln running its code as it unloads) makes 0.2.0-dev.33.23's checks, each
        // throwing as there, then registers nothing, logged once (R6, For R6 B19, C6, rule (b): 33.23 registered a body
        // nothing removed)
        if (!ModContext.TryCallerOrRetired("OwnedEntityRecords.DefineBody", out var caller)) return;
        OwnedEntityRuntime.Define(WorldStore.CallerMod("OwnedEntityRecords.DefineBody", caller), definition);
    }

    /// <summary>The body <see cref="DefineBody"/> registered under <paramref name="id"/> in this mod load, as it was given; null
    /// when the calling mod defined none by that ID. The caller's own, as each mod sees records for its own definitions: another
    /// mod's body reads null here, and so does code outside a mod. Server tick thread, as DefineBody: elsewhere it throws
    /// <see cref="InvalidOperationException"/>. A late call of a mod that has unloaded (its definitions went with it) reads null
    /// on any thread and never throws. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Called off the tick thread (use <c>Scheduler.Post</c>).</exception>
    /// <seealso cref="DefineBody"/>
    [ServerOnly, TickThreadOnly]
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: a late call from the mod's own thread
    public static OwnedEntityBodyDefinition? Body(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!BodyReader("OwnedEntityRecords.Body", Assembly.GetCallingAssembly(), out var mod)) return null;
        return mod is null ? null : OwnedEntityRuntime.BodyOf(mod, id);
    }

    /// <summary>Every body <see cref="DefineBody"/> registered for the calling mod in this mod load, as given, by ID (ordinal).
    /// The caller's own, as <see cref="Body"/>; empty outside a mod. Server tick thread, as <see cref="Body"/>: elsewhere it
    /// throws <see cref="InvalidOperationException"/>; a late call of a mod that has unloaded reads empty on any thread and never
    /// throws. Since 1.0.</summary>
    /// <exception cref="InvalidOperationException">Read off the tick thread (use <c>Scheduler.Post</c>).</exception>
    /// <seealso cref="DefineBody"/>
    [ServerOnly, TickThreadOnly]
    public static IReadOnlyList<OwnedEntityBodyDefinition> Bodies
    {
        [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]  // GetCallingAssembly: a late call from the mod's own thread
        get
        {
            if (!BodyReader("OwnedEntityRecords.Bodies", Assembly.GetCallingAssembly(), out var mod)) return [];
            return mod is null ? [] : OwnedEntityRuntime.BodiesOf(mod);
        }
    }

    // The mod whose code reads its bodies (ModContext.TryReader). A late call answers false first, on any thread and without the
    // tick check: from its tick frame, under its flow, or from its own thread with nothing flowed to it. Then the tick-thread rule
    // of DefineBody, which throws for a live caller off the tick. Null with true: no mod's code (Kiln's own), which reads nothing.
    private static bool BodyReader(string api, Assembly calling, out ModContext? mod)
    {
        if (!ModContext.TryReader(api, calling, out mod)) return false;
        Services.RequireTickThread(api);
        return true;
    }

    /// <summary>Restores the current record at the supplied feet position in the overworld, or returns its existing
    /// qualified body. Call after the character joins. The requested site must pass full placement clearance, or
    /// registered-collider clearance on a build whose collider registration is unqualified: every voxel and origin check
    /// passed and no registered collider touches the body, but a shape the engine has not registered can be missed. Any
    /// collider contact declines the site. A late call (the calling mod has unloaded: its thread, timer or await) restores
    /// nothing and answers the reason <c>OwnedRecordUnavailable</c> (since 1.0).</summary>
    [ServerOnly, TickThreadOnly]
    public static OwnedEntityRestoreResult Restore(OwnedEntityRecord expected, WorldPosition feet)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (Access("OwnedEntityRecords.Restore") is not (var store, var mod, var retired) || store.Unmatched || store.Find(expected.Owner, expected.Id, mod) is not { } current ||
            current.Session != expected.Session || current.Revision != expected.Revision || !current.DesiredPresence ||
            // the retired instance spawns no body (nothing of its unload would remove it): the checks above, then nothing
            retired is not null && ModContext.LateCall("OwnedEntityRecords.Restore", retired))
            return new(EntityRef.None, "OwnedRecordUnavailable");
        return OwnedEntityRuntime.Restore(current, feet);
    }
}
