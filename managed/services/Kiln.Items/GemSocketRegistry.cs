// SPDX-License-Identifier: MIT
// kiln:gemSockets (schema/registry/kiln/gemSockets.json; dev.32 round 3, lane G11b): Kiln's own declared registry of the gem
// sockets on gear besides weapons, one entry kiln:sockets: per kind (rings, armour, shields, other gear) whether it may hold a gem
// and how likely a new item of it rolls an empty socket. Kiln.Items is its binder: the resolved values are one more owner of what
// Gems.AllowSockets composes today, so the registry's allowed kinds are OR'd with every mod's call (ItemSockets.SetRegistryAllowed)
// and its roll chances go to kiln.items' socket_roll under an owner of their own (the highest chance of all owners wins). The
// defaults (nothing allowed, no roll) keep the game's behaviour. A mod built for the Gate that calls Gems.AllowSockets writes its
// layer here (Allow), so Conflicts shows it and its removal takes it back; an older mod's call keeps its own path, unchanged.
using System.Text.Json.Nodes;
using Kiln.Registry;

#pragma warning disable KILNX031

namespace Kiln;

internal static class GemSocketRegistry
{
    internal const string Name = "kiln:gemSockets", Entry = "kiln:sockets";
    // the kinds by their bit (ItemSockets.Rings .. Other), as the registry names them
    internal static readonly (uint Bit, string Field)[] Kinds =
        [(ItemSockets.Rings, "rings"), (ItemSockets.Armour, "armour"), (ItemSockets.Shields, "shields"), (ItemSockets.Other, "otherGear")];
    private static readonly object Lock = new();
    private static IDisposable? _watch;
    private static ulong _owner;
    private static readonly Dictionary<ModContext, ulong> Layers = new();  // a Gate mod's live change of the registry

    /// <summary>Takes the registry's values from the stage's end on (Kiln.Items' start). Without kiln.content's declared
    /// registries (an older one, a test without them) nothing changes.</summary>
    internal static void Start()
    {
        lock (Lock)
        {
            if (_watch != null) return;
            try { _watch = KilnDeclared.Watch(Name, Take); }
            catch (KilnUnavailableException) { }
        }
    }

    /// <summary>The allowed kind bits and the four roll chances (rings, armour, shields, other gear) of the registry's values.</summary>
    internal static (uint Allowed, float[] Chances) Decode(DeclaredRegistryValues v)
    {
        uint allowed = 0;
        var chances = new float[4];
        for (var i = 0; i < Kinds.Length; i++)
        {
            var (bit, field) = Kinds[i];
            if (v.Get(Entry, field + ".allowed", false)) allowed |= bit;
            var c = v.Get(Entry, field + ".rollChance", 0.0);
            chances[i] = c is > 0 and <= 1 ? (float)c : 0f;
        }
        return (allowed, chances);
    }

    private static void Take(DeclaredRegistryValues? v)
    {
        if (v is null || !v.Staged || !v.Contains(Entry)) return;
        var (allowed, c) = Decode(v);
        ItemSockets.SetRegistryAllowed(allowed);
        if (ItemSockets.ServerSocketsOn) ItemSockets.SetRoll(Owner, c[0], c[1], c[2], c[3]);
    }

    private static ulong Owner
    {
        get
        {
            lock (Lock)
                return _owner != 0 ? _owner : _owner = Backend.Current.OwnerCreate("kiln.gem-sockets");
        }
    }

    /// <summary>The IR edits of a Gate mod's Gems.AllowSockets(kinds, chance): each kind allowed, and its roll chance at least
    /// <paramref name="chance"/> (the highest chance wins, as across older mods' calls).</summary>
    internal static JsonArray Edits(uint kinds, float chance)
    {
        var edits = new JsonArray();
        foreach (var (bit, field) in Kinds)
        {
            if ((kinds & bit) == 0) continue;
            edits.Add(Edit(field + ".allowed", JsonValue.Create(true)));
            if (chance > 0) edits.Add(Edit(field + ".rollChance", new JsonObject { ["min"] = (double)chance }));
        }
        return edits;
    }

    private static JsonObject Edit(string field, JsonNode op) =>
        new() { ["registry"] = Name, ["select"] = new JsonObject { ["id"] = Entry }, ["field"] = field, ["op"] = op };

    /// <summary>A Gate mod's Gems.AllowSockets: its layer of kiln:gemSockets replaced by one with these kinds (none: its layer
    /// goes). Tick thread, the mod's call. Null when taken, else why not.</summary>
    internal static string? Allow(ModContext mod, uint kinds, float chance)
    {
        // ChangeDeclared owns the refusal for a retired Gate mod, including its RegistryContextException.
        ulong was;
        lock (Lock) Layers.Remove(mod, out was);
        if (was != 0) Registries.RevertDeclared(was);
        if (kinds == 0) return null;
        var change = Registries.ChangeDeclared(Edits(kinds, chance));
        if (change.Handle != 0)
        {
            bool watched;
            lock (Lock)
            {
                watched = mod.TryOnRetiring(() => { lock (Lock) Layers.Remove(mod); });
                if (watched) Layers[mod] = change.Handle;
            }
            if (!watched)
            {
                Registries.RevertDeclared(change.Handle);
                return "the mod has unloaded";
            }
        }
        if (change.Refused.Count > 0) return $"{Name} refused: " + string.Join("; ", change.Refused);
        return change.Handle == 0 ? $"{Name} took no edit" : null;
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _watch?.Dispose();
            _watch = null;
            Layers.Clear();
        }
        ItemSockets.SetRegistryAllowed(0);
    }
}
