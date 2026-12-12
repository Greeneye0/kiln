// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

public static partial class Blocks
{
    /// <summary>Enables <see cref="ZoneBlock.GroundAim"/> for one spell or ability in the calling mod's
    /// <c>blocks/*.json</c> for this load. Its delivery must be a stationary zone at <see cref="PlaceAt.Aim"/>.
    /// Call at the start of <see cref="Mod.OnLoad"/>, before <see cref="Find"/> or another block can compile it.
    /// The call reads the mod's data files without compiling them. Repeat it on each load.
    /// <para>Since 0.2.0-dev.32.38. For a mod that also runs on .37, omit <c>groundAim</c> in JSON and call
    /// this method by reflection when present. For C# definitions use <see cref="ZoneBlock.GroundAim"/> directly.</para></summary>
    /// <param name="name">The exact local block key, without a mod prefix.</param>
    /// <returns>True if selected, including a repeat before compilation. False if the key is invalid, missing,
    /// ambiguous, already compiling or compiled, the load no longer matches, or the JSON cannot be read
    /// as an eligible spell or ability.
    /// The ordinary compiler still validates the definition and reports its errors.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Called outside live mod code on the tick thread, during boot,
    /// while staging a block kind or while unloading.</exception>
    [TickThreadOnly]
    public static bool UseGroundAim(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!OnTickThread() || BootFrame.Current != null || KindTransaction.Current != null ||
            ModContext.CurrentMod is not { Alive: true, Unloading: false } caller ||
            ModContext.FindLive(caller.Info) != caller)
            throw new InvalidOperationException("Blocks.UseGroundAim must be called from a live mod on the tick thread");
        var id = caller.Info.Id;
        if (!Compiler.ValidName(name) || BootGeneration.Committed(id).Any(d => d.Key == name)) return false;

        // A late request must not transfer a service-owned, already compiled ledger to the caller.
        // In OnLoad the published mod snapshot still says Pending and has no live owner.
        var load = Mods.Get(id);
        if (load == null || (load.Info is { } info && ModContext.FindLive(info) is { } live && live != caller))
            return false;
        BlocksStartup.FollowLoad(load, caller.Owner);
        if (Mods_.TryGetValue(id, out var existing) && existing.DataLoaded &&
            (!existing.OwnedByMod || existing.Owner == caller.Owner)) return false;
        var mod = CallerMod();
        if (mod.Data is not { } data || mod.Handles.ContainsKey(name) || mod.Compiling.Contains(name) ||
            !mod.Pending.ContainsKey(name)) return false;

        BlockJson.DataEntry? target = null;
        foreach (var entry in data.Entries)
        {
            if (entry.Name != name) continue;
            if (target != null) return false;
            target = entry;
        }
        if (target == null || !SelectGroundAim(target)) return false;

        // Another load with the same id may call Find before the next data pass observes the unload.
        // Drop both pending selections and cached handles as the owning load retires.
        if (!data.WatchingGroundAimOwner)
        {
            data.WatchingGroundAimOwner = true;
            var owner = caller.Owner;
            caller.Retiring += () =>
            {
                if (mod.OwnedByMod && mod.Owner == owner) BlockJson.Unloaded(mod);
            };
        }
        return true;
    }

    private static bool SelectGroundAim(BlockJson.DataEntry entry)
    {
        try
        {
            if (entry.Section == "spells" && entry.Value.Deserialize<SpellBlock>(BlockJson.SharedOptions) is
                { Delivery: ZoneBlock { CanGroundAim: true } zone } spell)
                entry.Make = (m, key, _) => Compiler.Define(m, key, spell with { Delivery = zone with { GroundAim = true } });
            else if (entry.Section == "abilities" && entry.Value.Deserialize<AbilityBlock>(BlockJson.SharedOptions) is
                { Delivery: ZoneBlock { CanGroundAim: true } area } ability)
                entry.Make = (m, key, _) => Compiler.Define(m, key, ability with { Delivery = area with { GroundAim = true } });
            else return false;
            return true;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return false; // Keep the original reader so the data pass reports the file and field.
        }
    }
}
