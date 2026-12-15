// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace BuffRoomTest;

// Run on a fresh server for each trial. The buff mirror and the early reservations live for the process.
public sealed class BuffRoomMod : Mod
{
    private const int Count = 39;
    private readonly HashSet<Guid> _ids = new();
    private bool _checked;

    public override void OnLoad()
    {
        if (!Content.GameDataAvailable)
        {
            Log.Info("buff-room-test done FAIL no game data");
            return;
        }
        for (int i = 0; i < Count; ++i)
        {
            var id = Guid.Parse($"de98d7d6-b372-401e-93b7-{i:D12}");
            _ids.Add(id);
            Content.Buffs.Define(new GameDataClone
            {
                Guid = id, Name = $"ColdStart_{i:D2}",
                Base = "0x5f425faf"  // the same game buff as gamedata-test/Caps
            });
        }
        Log.Info($"buff-room-test OnLoad defined {_ids.Count}");
        Content.OnReady(_ => CheckRoom());
    }

    private void CheckRoom()
    {
        if (_checked) return;
        _checked = true;
        var budget = Content.Buffs.GetBudget();
        var entries = Content.Buffs.Definitions().Where(d => _ids.Contains(d.Guid)).ToArray();
        int registered = entries.Where(d => d.State == "registered" && !d.IsPlaceholder).Select(d => d.Guid).Distinct().Count();
        var clones = JsonNode.Parse(Content.GameDataStatus())?["clones"];
        var lookups = clones?["buffLookups"] as JsonObject;
        int found = lookups?.Count(kv => Guid.TryParse(kv.Key, out var id) && _ids.Contains(id) &&
                                       kv.Value?["server"]?.GetValue<bool>() == true) ?? 0;
        bool ok = budget.Ok && budget.Budget.KilnUsed == Count && registered == Count && found == Count;
        if (!ok)
            Log.Info($"buff-room-test first error {entries.FirstOrDefault(e => e.Error != null)?.Error}, mirror {clones?["buffCopy"]}");
        Log.Info($"buff-room-test done {(ok ? "PASS" : "FAIL")} room={budget.Budget.Capacity} used={budget.Budget.KilnUsed} registered={registered} found={found}");
    }
}
