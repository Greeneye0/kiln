// SPDX-License-Identifier: MIT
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
    /// unloaded: its thread, timer or await) registers nothing (since 1.0).</summary>
    /// <seealso cref="Body"/>
    /// <seealso cref="Bodies"/>
    [ServerOnly, TickThreadOnly]
    public static void DefineBody(OwnedEntityBodyDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (WorldStore.IsLate("OwnedEntityRecords.DefineBody", out var caller)) return;
        OwnedEntityRuntime.Define(WorldStore.CallerMod("OwnedEntityRecords.DefineBody", caller), definition);
    }

    /// <summary>The body <see cref="DefineBody"/> registered under <paramref name="id"/> in this mod load, as it was given; null
    /// when the calling mod defined none by that ID. The caller's own, as each mod sees records for its own definitions: another
    /// mod's body reads null here. Null as well for a late call of a mod that has unloaded (its definitions went with it). Since
    /// 1.0.</summary>
    /// <seealso cref="DefineBody"/>
    [ServerOnly, TickThreadOnly]
    public static OwnedEntityBodyDefinition? Body(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!ModContext.TryCaller("OwnedEntityRecords.Body", out var mod) || mod is null) return null;
        Services.RequireTickThread("OwnedEntityRecords.Body");
        return OwnedEntityRuntime.BodyOf(mod, id);
    }

    /// <summary>Every body <see cref="DefineBody"/> registered for the calling mod in this mod load, as given, by ID (ordinal).
    /// The caller's own, as <see cref="Body"/>; empty for a late call of a mod that has unloaded. Since 1.0.</summary>
    /// <seealso cref="DefineBody"/>
    [ServerOnly, TickThreadOnly]
    public static IReadOnlyList<OwnedEntityBodyDefinition> Bodies
    {
        get
        {
            if (!ModContext.TryCaller("OwnedEntityRecords.Bodies", out var mod) || mod is null) return [];
            Services.RequireTickThread("OwnedEntityRecords.Bodies");
            return OwnedEntityRuntime.BodiesOf(mod);
        }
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
        if (Access("OwnedEntityRecords.Restore") is not (var store, var mod) || store.Unmatched || store.Find(expected.Owner, expected.Id, mod) is not { } current ||
            current.Session != expected.Session || current.Revision != expected.Revision || !current.DesiredPresence)
            return new(EntityRef.None, "OwnedRecordUnavailable");
        return OwnedEntityRuntime.Restore(current, feet);
    }
}
