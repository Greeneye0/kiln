// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;

namespace Kiln;

// Both the server gear bridge and the client's tooltip use the live perk registry. Game names use
// the same collision suffixes as the "perks" registry. Cloned blocks retain their qualified names.
internal static class PerkNames
{
    private static readonly Catalog Live = new();

    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255", Justification = "Register the name bridge without a reverse dependency on Blocks.")]
    internal static void Register() => GearPerkBindings.Catalog = Live;

    internal static bool TryResolve(string stableName, out uint perkId, out string displayName)
    {
        if (Live.Find(stableName) is { } perk)
        {
            perkId = perk.Id;
            displayName = perk.DisplayName;
            return true;
        }
        perkId = 0;
        displayName = Display(stableName);
        return false;
    }

    internal static string Display(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Equals("none", StringComparison.OrdinalIgnoreCase)) return "None";
        var key = name.Contains(':') ? name : "game:" + DisplayNames.StableName(name);
        return DisplayNames.Entry("perks", key).Name;
    }

    internal sealed class Catalog : IPerkCatalog
    {
        private Dictionary<string, GameDataEntry> _byName = [];
        private Dictionary<uint, string> _gameNames = [];
        private long _session = -1;
        private int _count = -1;

        private void Refresh()
        {
            var count = Content.Perks.Count;
            if (count == _count && _session == Lifecycle.ServerSession) return;
            var games = new List<(string Name, uint Id, Guid Guid, GameDataEntry Entry)>();
            for (int i = 0; i < count; ++i)
            {
                var entry = Content.Perks[i];
                if (!entry.IsClone) games.Add((entry.Name, entry.Id, entry.Guid, entry));
            }
            _byName = ContentRegistryNames.Index(games, static (_, guid) => $"perk_{guid.ToString("N")[..8]}");
            _gameNames = [];
            foreach (var (key, entry) in _byName)
                _gameNames[entry.Id] = key; // prefer the disambiguated name when present
            _session = Lifecycle.ServerSession;
            _count = count;
        }

        private static PerkIdentity? Named(GameDataEntry? entry, string name)
        {
            if (entry == null || entry.Id == 0) return null;
            return new(name, entry.DisplayName, entry.Id);
        }

        // The optional content registry can be absent while the world starts or tears down.
        // An unresolved name leaves ordinary gear reads and client tooltips available.
        private static bool Unavailable(Exception e) =>
            e is KilnUnavailableException or ArgumentException or InvalidOperationException or NotSupportedException;

        public PerkIdentity? Find(string name)
        {
            try { return ByName(name); }
            catch (Exception e) when (Unavailable(e)) { return null; }
        }

        private PerkIdentity? ByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (name.Equals("none", StringComparison.OrdinalIgnoreCase)) return new("none", "None", 0);
            if (!Content.GameDataAvailable) return null;
            int colon = name.IndexOf(':');
            if (colon > 0 && !name.StartsWith("game:", StringComparison.OrdinalIgnoreCase))
            {
                var mod = name[..colon];
                var block = name[(colon + 1)..];
                if (block.Length == 0 || block.Contains(':')) return null;
                // PerkBlock.Was can give this perk a different GUID from the one derived from its current name.
                // Use the registered handle, or the clone's actual game name on a content-synced client.
                var handle = Blocks.Find(block, mod);
                if (handle != null && handle is not BlockHandle<PerkBlock>) return null;
                var entry = handle != null ? Content.Perks.Get(handle.Guid) : Content.Perks.Get($"{mod}.{block}");
                return entry is { IsClone: true } ? Named(entry, name) : null;
            }
            if (Guid.TryParse(name, out var guid))
                return Content.Perks.Get(guid) is { } byGuid ? Find(byGuid.Id) : null;
            if (colon < 0 && BlocksBridge.CallerModId is { } caller && Blocks.Find(name, caller) is BlockHandle<PerkBlock> own)
                return Named(Content.Perks.Get(own.Guid), own.ToString());
            Refresh();
            var key = colon < 0 ? "game:" + DisplayNames.StableName(name) : name.ToLowerInvariant();
            return _byName.TryGetValue(key, out var game) ? Named(game, _gameNames[game.Id]) : null;
        }

        public PerkIdentity? Find(uint id)
        {
            try { return ById(id); }
            catch (Exception e) when (Unavailable(e)) { return null; }
        }

        private PerkIdentity? ById(uint id)
        {
            if (id == 0) return new("none", "None", 0);
            if (!Content.GameDataAvailable) return null;
            Refresh();
            if (_gameNames.TryGetValue(id, out var key)) return Named(_byName[key], key);
            if (Content.Perks.Get(id) is not { IsClone: true } entry) return null;
            return Named(entry, CloneName(entry.Name, entry.Guid));
        }

        internal static string CloneName(string gameName, Guid guid)
        {
            // Both the mod id and the block name can contain periods. Check the identity at each
            // boundary. A renamed block with Was keeps its original GUID on the registered handle.
            for (int dot = gameName.IndexOf('.'); dot > 0 && dot < gameName.Length - 1; dot = gameName.IndexOf('.', dot + 1))
            {
                string mod = gameName[..dot], block = gameName[(dot + 1)..];
                if (BlockIds.Derive(mod, "perk", block) == guid) return $"{mod}:{block}";
            }
            foreach (var mod in Blocks.AllMods)
            {
                if (!gameName.StartsWith(mod.Id + ".", StringComparison.Ordinal)) continue;
                if (mod.Handles.TryGetValue(gameName[(mod.Id.Length + 1)..], out var handle) &&
                    handle is BlockHandle<PerkBlock> perk && perk.Guid == guid) return perk.ToString();
            }
            return guid.ToString();
        }
    }
}
