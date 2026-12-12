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
        Services.RequireTickThread("Blocks.UseGroundAim");
        if (BootFrame.Current != null || KindTransaction.Current != null ||
            ModContext.CurrentMod is not { Alive: true, Unloading: false } caller ||
            ModContext.FindLive(caller.Info) != caller)
            throw new InvalidOperationException("Blocks.UseGroundAim must be called from a live mod on the tick thread");
        var id = caller.Info.Id;
        if (!Compiler.ValidName(name) || BootGeneration.Committed(id).Any(d => d.Key == name)) return false;

        // During OnLoad the snapshot is Pending and may also list a failed source with this id first.
        // Read the caller's directory and never take over a service's already active ledger.
        var load = Mods.Get(id);
        if (load is { IsLoaded: true })
        {
            if (load.Info == null || ModContext.FindLive(load.Info) != caller) return false;
        }
        else
            load = Mods.All.FirstOrDefault(m => m.Id == id && m.State == ModState.Pending && m.Directory == caller.Info.Directory);
        if (load == null || load.Directory.Length == 0 || load.Directory != caller.Info.Directory) return false;
        BlocksStartup.FollowLoad(load, caller.Owner);
        if (Mods_.TryGetValue(id, out var existing) && !existing.OwnedByMod &&
            (existing.DataLoaded || existing.Data != null || !existing.Handles.IsEmpty)) return false;
        var mod = CallerLedger();
        if (mod.DataLoaded) return false;
        if (mod.Data == null) BlockJson.Read(mod, caller.Info.Directory, duringRegistration: true);
        var data = mod.Data!;

        // A miss also read the files. A later Find can cache handles before retirement in either case.
        if (!data.WatchingGroundAimOwner)
        {
            data.WatchingGroundAimOwner = true;
            var owner = caller.Owner;
            caller.Retiring += () => BlocksStartup.Retired(mod, owner);
        }
        if (mod.Handles.ContainsKey(name) || mod.Compiling.Contains(name) || !mod.Pending.ContainsKey(name)) return false;

        BlockJson.DataEntry? target = null;
        foreach (var entry in data.Entries)
        {
            if (entry.Name != name) continue;
            if (target != null) return false;
            target = entry;
        }
        return target != null && SelectGroundAim(target);
    }

    private static bool SelectGroundAim(BlockJson.DataEntry entry)
    {
        try
        {
            // As in the ordinary reader, each staging or retry gets fresh nested lists and inline blocks.
            if (entry.Section == "spells" && Spell(entry.Value) != null)
                entry.Make = static (m, key, json) => Compiler.Define(m, key, Spell(json)!);
            else if (entry.Section == "abilities" && Ability(entry.Value) != null)
                entry.Make = static (m, key, json) => Compiler.Define(m, key, Ability(json)!);
            else return false;
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false; // Keep the original reader so the data pass reports the file and field.
        }

        static SpellBlock? Spell(JsonElement json) => json.Deserialize<SpellBlock>(BlockJson.SharedOptions) is
            { Delivery: ZoneBlock { CanGroundAim: true } zone } spell ? spell with { Delivery = zone with { GroundAim = true } } : null;

        static AbilityBlock? Ability(JsonElement json) => json.Deserialize<AbilityBlock>(BlockJson.SharedOptions) is
            { Delivery: ZoneBlock { CanGroundAim: true } zone } ability ? ability with { Delivery = zone with { GroundAim = true } } : null;
    }
}
