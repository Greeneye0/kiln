// SPDX-License-Identifier: MIT
// Lab probe for registry.adopted-entries: dumps every adopted front-end entry and refusal from state/registry.json
// plus definition GUIDs/IDs, then runs late-bot item+buff, live edit+revert, and mod unload+load commands.
// Lines: "adopt-probe: ADOPT_ENTRY|ADOPT_REFUSAL|ADOPT_SUMMARY|BOT_CHECK|LIVE_EDIT|UNLOAD_RELOAD|DONE|FAILED ...".
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;

namespace AdoptProbe;

public sealed class AdoptProbeMod : Mod
{
    private static readonly Guid CodeItem01Guid = Guid.Parse("a1003339-0001-4000-8000-000000000001");
    private static readonly Guid PackItem01Guid = Guid.Parse("a1003339-0003-4000-8000-000000000001");
    private static readonly Guid PackBuff01Guid = Guid.Parse("a1003339-0005-4000-8000-000000000001");
    private static readonly Guid BulkBuff500Guid = Guid.Parse("b1003339-0001-4000-8000-0000000001f4");

    private const int ExpectedMixCount = 23;
    private const int ExpectedBulkCount = 1000;
    private const int ExpectedAdoptedTotal = ExpectedMixCount + ExpectedBulkCount;

    private ulong _contentGen;
    private ulong _worldLoadGen;
    private readonly HashSet<uint> _gainedBuffs = [];

    private void Say(string kind, JsonObject data) => Log.Info($"adopt-probe: {kind} {data.ToJsonString()}");

    public override void OnLoad()
    {
        Content.OnReady(ev => { if (ev.Generation > _contentGen) _contentGen = ev.Generation; });
        if (Registries.Available)
        {
            Registries.Ready += ready =>
            {
                if (ready.Phase == RegistryReadyPhase.WorldLoad && ready.Generation > _worldLoadGen)
                    _worldLoadGen = ready.Generation;
            };
        }
        Events.On<BuffGainedEvent>(ev =>
        {
            if (ev.Buff.Value != 0) _gainedBuffs.Add(ev.Buff.Value);
        });
        Commands.Register("adoptlab", OnCommand,
            usage: "<bot-check|live-edit|unload-reload>",
            description: "Registry adopted-entries lab commands");
        _ = RunInitialDump();
    }

    private static bool WorldRunning => Content.Ready && Saves.WorldDataReady && Saves.Status?.State == "running";

    private ulong CurrentContentGen() => Math.Max(Content.Status()?.Generation ?? 0, _contentGen);

    private async Task Steps(int n)
    {
        for (int i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private string RegistryJsonPath()
    {
        var modDir = Mods.Get("adopt-probe")?.Directory
            ?? throw new InvalidOperationException("adopt-probe directory not found");
        return Path.GetFullPath(Path.Combine(modDir, "..", "..", "state", "registry.json"));
    }

    // Matches native registry_entries.cpp front_end_id(mod, name).
    private static string FrontEndId(string mod, string name)
    {
        var m = mod.ToLowerInvariant();
        var n = name.ToLowerInvariant();
        if (n.StartsWith(m + ".", StringComparison.Ordinal) || n.StartsWith(m + ":", StringComparison.Ordinal))
            n = n[(m.Length + 1)..];
        var sb = new StringBuilder(n.Length);
        foreach (var c in n)
            sb.Append((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '.' or '_' or '-' ? c : '_');
        return m + ":" + sb;
    }

    private static JsonNode? Canonicalize(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonObject obj)
        {
            var sorted = new JsonObject();
            foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
                sorted[kv.Key] = Canonicalize(kv.Value);
            return sorted;
        }
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr) copy.Add(Canonicalize(item));
            return copy;
        }
        return node.DeepClone();
    }

    private static Dictionary<(string Registry, string Id), (string Guid, string Num)> CollectDefinitionIds()
    {
        var map = new Dictionary<(string Registry, string Id), (string Guid, string Num)>();
        void Put(string reg, string mod, string name, Guid guid, uint id)
        {
            if (string.IsNullOrEmpty(mod) || string.IsNullOrEmpty(name) || guid == Guid.Empty) return;
            var feId = FrontEndId(mod, name);
            var guidText = guid.ToString("D").ToLowerInvariant();
            var numText = $"0x{id:x8}";
            if (!map.TryAdd((reg, feId), (guidText, numText)))
                map.TryAdd((reg, $"{feId}-{guidText[..8]}"), (guidText, numText));
        }

        foreach (var d in NewContent.Definitions())
        {
            if (d.IsPlaceholder || d.Mod is null) continue;
            var reg = d.Kind == ContentKind.Items ? "items" : d.Kind == ContentKind.Recipes ? "recipes" : null;
            if (reg is not null) Put(reg, d.Mod, d.Name, d.Guid, d.Id);
        }
        if (Content.GameDataAvailable)
        {
            foreach (var d in Content.GameDataDefinitions())
            {
                if (d.IsPlaceholder || d.Mod is null) continue;
                switch (d.Section)
                {
                    case GameDataSection.Buffs:
                        Put("buffs", d.Mod, d.Name, d.Guid, d.Id);
                        break;
                    case GameDataSection.Perks:
                        Put("perks", d.Mod, d.Name, d.Guid, d.Id);
                        break;
                    case GameDataSection.Sequences:
                        Put("abilities", d.Mod, d.Name, d.Guid, d.Id);
                        break;
                    case GameDataSection.Templates:
                        Put("creatures", d.Mod, d.Name, d.Guid, d.Id);
                        Put("impacts", d.Mod, d.Name, d.Guid, d.Id);
                        Put("storage", d.Mod, d.Name, d.Guid, d.Id);
                        break;
                }
            }
        }
        return map;
    }

    private async Task<JsonObject> WaitForWorldLoadRegistryJson()
    {
        var path = RegistryJsonPath();
        JsonObject? latest = null;
        DateTime lastWrite = DateTime.MinValue;
        long lastLen = -1;
        for (int i = 0; i < 90; i++)
        {
            if (File.Exists(path))
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.LastWriteTimeUtc != lastWrite || fi.Length != lastLen)
                    {
                        lastWrite = fi.LastWriteTimeUtc;
                        lastLen = fi.Length;
                        var text = File.ReadAllText(path);
                        if (JsonNode.Parse(text) is JsonObject doc && (string?)doc["phase"] == "worldLoad")
                        {
                            latest = doc;
                            var gen = (ulong?)doc["generation"] ?? 0;
                            var added = doc["added"] as JsonArray;
                            var frontEndCount = added?.OfType<JsonObject>()
                                .Count(r => ((string?)r["source"] ?? "").StartsWith("front-end:", StringComparison.Ordinal)) ?? 0;
                            if (gen >= _worldLoadGen && frontEndCount >= ExpectedAdoptedTotal)
                                return doc;
                        }
                    }
                }
                catch (IOException) { }
                catch (JsonException) { }
            }
            await Steps(10);
        }
        return latest ?? throw new InvalidOperationException($"state/registry.json never reached worldLoad at {path}");
    }

    private async Task RunInitialDump()
    {
        try
        {
            for (int tick = 0; tick < 3600; tick++)
            {
                if (WorldRunning && _worldLoadGen > 0) break;
                await Context.Scheduler.NextTick();
            }
            if (!WorldRunning || _worldLoadGen == 0)
                throw new InvalidOperationException($"world/registry not ready (running={WorldRunning}, worldLoadGen={_worldLoadGen})");

            var doc = await WaitForWorldLoadRegistryJson();
            var defIds = CollectDefinitionIds();

            var fieldsByEntry = new Dictionary<(string Registry, string Id), SortedDictionary<string, JsonObject>>();
            foreach (var node in doc["fields"] as JsonArray ?? [])
            {
                if (node is not JsonObject f) continue;
                var reg = (string?)f["registry"] ?? "";
                var id = (string?)f["id"] ?? "";
                var fname = (string?)f["field"] ?? "";
                if (reg.Length == 0 || id.Length == 0 || fname.Length == 0) continue;
                if (!fieldsByEntry.TryGetValue((reg, id), out var map))
                    fieldsByEntry[(reg, id)] = map = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
                map[fname] = new JsonObject
                {
                    ["result"] = Canonicalize(f["result"]),
                    ["winner"] = (string?)f["winner"],
                };
            }

            var adoptedRows = (doc["added"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Where(r => ((string?)r["source"] ?? "").StartsWith("front-end:", StringComparison.Ordinal))
                .OrderBy(r => (string?)r["id"] ?? "", StringComparer.Ordinal)
                .ThenBy(r => (string?)r["registry"] ?? "", StringComparer.Ordinal)
                .ToList();

            int editedEntries = 0;
            int missingGuidCount = 0;
            foreach (var r in adoptedRows)
            {
                var reg = (string?)r["registry"] ?? "";
                var id = (string?)r["id"] ?? "";
                var hasIds = defIds.TryGetValue((reg, id), out var pair);
                if (!hasIds) missingGuidCount++;
                var fieldsObj = new JsonObject();
                if (fieldsByEntry.TryGetValue((reg, id), out var fmap))
                {
                    editedEntries++;
                    foreach (var kv in fmap)
                        fieldsObj[kv.Key] = kv.Value.DeepClone();
                }
                var entryObj = new JsonObject
                {
                    ["registry"] = reg,
                    ["id"] = id,
                    ["mod"] = (string?)r["mod"],
                    ["source"] = (string?)r["source"],
                    ["like"] = (string?)r["like"],
                    ["state"] = (string?)r["state"],
                    ["guid"] = hasIds ? pair.Guid : null,
                    ["num"] = hasIds ? pair.Num : null,
                    ["fields"] = fieldsObj,
                };
                Say("ADOPT_ENTRY", entryObj);
            }

            var refusedRows = (doc["refused"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            for (int i = 0; i < refusedRows.Count; i++)
            {
                var rf = refusedRows[i];
                Say("ADOPT_REFUSAL", new JsonObject
                {
                    ["i"] = i,
                    ["mod"] = (string?)rf["mod"],
                    ["source"] = (string?)rf["source"],
                    ["stage"] = (string?)rf["stage"],
                    ["n"] = (int?)rf["n"],
                    ["registry"] = (string?)rf["registry"],
                    ["id"] = (string?)rf["id"],
                    ["field"] = (string?)rf["field"],
                    ["reason"] = (string?)rf["reason"],
                });
            }

            // Read back representative edited values directly through Registries.Read too.
            int codeItem01Stack = -1, blockShardStack = -1, packItem02Stack = -1, creatureLevel = -1;
            double packBuffDur = -1, bulkBuff500Dur = -1, bulkBuff0042Dur = -1, impactLife = -1;
            bool recipeHasTwigs = false;
            int swordPerksCount = -1;
            string? swordFirstPerk = null;
            Registries.Read(stage =>
            {
                codeItem01Stack = stage.Items["adopt-mix:code_item_01"].MaxStack;
                blockShardStack = stage.Items["adopt-mix:block-shard"].MaxStack;
                packItem02Stack = stage.Items["adopt-mix:pack_item_02"].MaxStack;
                packBuffDur = stage.Buffs["adopt-mix:pack_buff_01"].Duration.TotalSeconds;
                bulkBuff500Dur = stage.Buffs["adopt-bulk:bulk_buff_0500"].Duration.TotalSeconds;
                bulkBuff0042Dur = stage.Buffs["adopt-bulk:bulk_buff_0042"].Duration.TotalSeconds;
                creatureLevel = stage.Creatures["adopt-mix:pack_creature_01"].Level;
                impactLife = stage.Impacts["adopt-mix:pack_impact_01"].Lifetime.TotalSeconds;
                var inputs = stage.Recipes["adopt-mix:code_recipe_01"].Inputs;
                for (int k = 0; k < inputs.Count; k++)
                {
                    if (inputs[k].Item.ToString() == "game:material_t1_twigs" && inputs[k].Count == 2)
                        recipeHasTwigs = true;
                }
                var perks = stage.Items["adopt-mix:code_item_03"].Perks;
                swordPerksCount = perks.Count;
                if (perks.Count > 0) swordFirstPerk = perks[0].ToString();
            });

            var trunc = doc["truncated"] as JsonObject;
            Say("ADOPT_SUMMARY", new JsonObject
            {
                ["adopted"] = adoptedRows.Count,
                ["refused"] = refusedRows.Count,
                ["edited_entries"] = editedEntries,
                ["missing_guids"] = missingGuidCount,
                ["truncated_added"] = (int?)trunc?["added"] ?? -1,
                ["truncated_fields"] = (int?)trunc?["fields"] ?? -1,
                ["truncated_refused"] = (int?)trunc?["refused"] ?? -1,
                ["code_item_01_stack"] = codeItem01Stack,
                ["block_shard_stack"] = blockShardStack,
                ["pack_item_02_stack"] = packItem02Stack,
                ["pack_buff_01_dur"] = packBuffDur,
                ["bulk_buff_0500_dur"] = bulkBuff500Dur,
                ["bulk_buff_0042_dur"] = bulkBuff0042Dur,
                ["creature_01_level"] = creatureLevel,
                ["impact_01_life"] = impactLife,
                ["recipe_has_twigs"] = recipeHasTwigs,
                ["sword_perks_count"] = swordPerksCount,
                ["sword_first_perk"] = swordFirstPerk,
            });
            Log.Info("adopt-probe: DONE");
        }
        catch (Exception ex)
        {
            Log.Error($"adopt-probe: FAILED {ex}");
        }
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        var player = ctx.Source.IsPlayer && !ctx.Source.Player.IsNone
            ? ctx.Source.Player
            : Players.All.FirstOrDefault(p => p.InGame && !p.Entity.IsNone)?.Entity ?? EntityId.None;
        _ = RunCommand(verb, player);
    }

    private async Task RunCommand(string verb, EntityId player)
    {
        try
        {
            switch (verb)
            {
                case "bot-check":
                    await DoBotCheck(player);
                    break;
                case "live-edit":
                    await DoLiveEdit();
                    break;
                case "unload-reload":
                    await DoUnloadReload();
                    break;
                default:
                    Log.Error($"adopt-probe: FAILED unknown command '{verb}'");
                    return;
            }
            Log.Info("adopt-probe: DONE");
        }
        catch (Exception ex)
        {
            Log.Error($"adopt-probe: FAILED {verb}: {ex}");
        }
    }

    private async Task DoBotCheck(EntityId player)
    {
        if (player.IsNone) throw new InvalidOperationException("no active player");
        var codeId = NewContent.IdOf(CodeItem01Guid);
        var packId = NewContent.IdOf(PackItem01Guid);

        var g1 = await Items.Give(player, new ItemId(codeId), 5);
        var g2 = await Items.Give(player, new ItemId(packId), 3);
        await Steps(10);

        var bag = Items.Read(player);
        int codeCount = bag?.Slots.Where(s => s.Item.Value == codeId).Sum(s => s.Count) ?? -1;
        int packCount = bag?.Slots.Where(s => s.Item.Value == packId).Sum(s => s.Count) ?? -1;

        var packBuffId = Abilities.IdOf(PackBuff01Guid);
        var bulkBuffId = Abilities.IdOf(BulkBuff500Guid);
        _gainedBuffs.Remove(packBuffId);
        _gainedBuffs.Remove(bulkBuffId);

        var b1 = await Abilities.ApplyBuff(player, PackBuff01Guid);
        var b2 = await Abilities.ApplyBuff(player, BulkBuff500Guid);
        await Steps(15);

        var buffs = Abilities.BuffsOf(player);
        var activePack = buffs.FirstOrDefault(b => b.Id == packBuffId);
        var activeBulk = buffs.FirstOrDefault(b => b.Id == bulkBuffId);

        Say("BOT_CHECK", new JsonObject
        {
            ["give_code_ok"] = g1.Ok,
            ["give_pack_ok"] = g2.Ok,
            ["code_item_count"] = codeCount,
            ["pack_item_count"] = packCount,
            ["code_item_id"] = $"0x{codeId:x8}",
            ["pack_item_id"] = $"0x{packId:x8}",
            ["apply_pack_buff_ok"] = !b1.IsNone,
            ["apply_bulk_buff_ok"] = !b2.IsNone,
            ["has_pack_buff"] = activePack != default,
            ["has_bulk_buff"] = activeBulk != default,
            ["pack_buff_rem"] = activePack != default && activePack.Remaining.HasValue ? Math.Round(activePack.Remaining.Value.TotalSeconds, 1) : -1,
            ["bulk_buff_rem"] = activeBulk != default && activeBulk.Remaining.HasValue ? Math.Round(activeBulk.Remaining.Value.TotalSeconds, 1) : -1,
            ["gained_pack_event"] = _gainedBuffs.Contains(packBuffId),
            ["gained_bulk_event"] = _gainedBuffs.Contains(bulkBuffId),
        });
    }

    private static double ReadGameBuffDuration(string name)
    {
        var v = Content.Buffs.Get(name)?.Get("defaultLifeTime");
        return v.HasValue ? v.Value.AsDouble : -1;
    }

    private async Task DoLiveEdit()
    {
        var buffId = new RegistryId("adopt-bulk:bulk_buff_0500");
        var itemId = new RegistryId("adopt-mix:code_item_01");

        double regBeforeDur = -1, regAfterDur = -1, regRevDur = -1;
        string regBeforeRarity = "", regAfterRarity = "", regRevRarity = "";

        Registries.Read(s =>
        {
            regBeforeDur = s.Buffs[buffId].Duration.TotalSeconds;
            regBeforeRarity = s.Items[itemId].Rarity.ToString();
        });
        var gameBeforeDur = ReadGameBuffDuration("adopt-bulk.bulk_buff_0500");

        var change = Registries.Change(s =>
        {
            s.Buffs[buffId].Duration = TimeSpan.FromSeconds(321);
            s.Items[itemId].Rarity = RegistryRarity.Epic;
        });
        var changeRes = change.Result;
        await Steps(5);

        Registries.Read(s =>
        {
            regAfterDur = s.Buffs[buffId].Duration.TotalSeconds;
            regAfterRarity = s.Items[itemId].Rarity.ToString();
        });
        var gameAfterDur = ReadGameBuffDuration("adopt-bulk.bulk_buff_0500");

        var revert = change.Revert();
        await Steps(5);

        Registries.Read(s =>
        {
            regRevDur = s.Buffs[buffId].Duration.TotalSeconds;
            regRevRarity = s.Items[itemId].Rarity.ToString();
        });
        var gameRevDur = ReadGameBuffDuration("adopt-bulk.bulk_buff_0500");

        Say("LIVE_EDIT", new JsonObject
        {
            ["change_ok"] = changeRes.Ok,
            ["change_outcome"] = changeRes.Outcome.ToString(),
            ["change_reason"] = changeRes.Reason,
            ["revert_ok"] = revert.Ok,
            ["revert_outcome"] = revert.Outcome.ToString(),
            ["revert_reason"] = revert.Reason,
            ["reg_before_dur"] = regBeforeDur,
            ["reg_after_dur"] = regAfterDur,
            ["reg_reverted_dur"] = regRevDur,
            ["game_before_dur"] = gameBeforeDur,
            ["game_after_dur"] = gameAfterDur,
            ["game_reverted_dur"] = gameRevDur,
            ["reg_before_rarity"] = regBeforeRarity,
            ["reg_after_rarity"] = regAfterRarity,
            ["reg_reverted_rarity"] = regRevRarity,
        });
    }

    private static (int Reg, int Orph, List<string> ActiveGuids) CountModEntries(string modId)
    {
        int reg = 0, orph = 0;
        var guids = new List<string>();
        foreach (var d in NewContent.Definitions())
        {
            if (d.IsPlaceholder || d.Mod != modId) continue;
            if (d.State == "orphaned") orph++;
            else if (d.State is "registered" or "restored")
            {
                reg++;
                guids.Add($"{d.Kind}:{d.Guid:D}");
            }
        }
        if (Content.GameDataAvailable)
        {
            foreach (var d in Content.GameDataDefinitions())
            {
                if (d.IsPlaceholder || d.Mod != modId) continue;
                if (d.State == "orphaned") orph++;
                else if (d.State is "registered" or "restored")
                {
                    reg++;
                    guids.Add($"{d.Section}:{d.Guid:D}");
                }
            }
        }
        guids.Sort(StringComparer.Ordinal);
        return (reg, orph, guids);
    }

    private async Task WaitForContentGen(ulong before)
    {
        for (int i = 0; i < 600; i++)
        {
            if (CurrentContentGen() > before) return;
            await Context.Scheduler.NextTick();
        }
    }

    private async Task DoUnloadReload()
    {
        var mixDir = Mods.Get("adopt-mix")?.Directory
            ?? throw new InvalidOperationException("adopt-mix is not loaded");

        var mixBefore = CountModEntries("adopt-mix");
        var bulkBefore = CountModEntries("adopt-bulk");

        var genBeforeUnload = CurrentContentGen();
        var unload = await Mods.UnloadAsync("adopt-mix");
        if (unload.Ok) await WaitForContentGen(genBeforeUnload);
        await Steps(25);

        var mixUnloaded = CountModEntries("adopt-mix");
        var bulkUnloaded = CountModEntries("adopt-bulk");
        double bulkDurWhileUnloaded = -1;
        Registries.Read(s => bulkDurWhileUnloaded = s.Buffs["adopt-bulk:bulk_buff_0500"].Duration.TotalSeconds);

        var genBeforeLoad = CurrentContentGen();
        var load = await Mods.LoadAsync(mixDir);
        if (load.Ok) await WaitForContentGen(genBeforeLoad);
        await Steps(25);

        var mixBack = CountModEntries("adopt-mix");
        var bulkBack = CountModEntries("adopt-bulk");
        int mixStackAfter = -1;
        double bulkDurAfter = -1;
        Registries.Read(s =>
        {
            mixStackAfter = s.Items["adopt-mix:code_item_01"].MaxStack;
            bulkDurAfter = s.Buffs["adopt-bulk:bulk_buff_0500"].Duration.TotalSeconds;
        });

        Say("UNLOAD_RELOAD", new JsonObject
        {
            ["unload_ok"] = unload.Ok,
            ["unload_msg"] = unload.Message,
            ["load_ok"] = load.Ok,
            ["load_msg"] = load.Message,
            ["mix_before_reg"] = mixBefore.Reg,
            ["mix_before_orph"] = mixBefore.Orph,
            ["mix_unloaded_reg"] = mixUnloaded.Reg,
            ["mix_unloaded_orph"] = mixUnloaded.Orph,
            ["mix_back_reg"] = mixBack.Reg,
            ["mix_back_orph"] = mixBack.Orph,
            ["mix_same_guids"] = mixBefore.ActiveGuids.SequenceEqual(mixBack.ActiveGuids),
            ["bulk_before_reg"] = bulkBefore.Reg,
            ["bulk_unloaded_reg"] = bulkUnloaded.Reg,
            ["bulk_back_reg"] = bulkBack.Reg,
            ["bulk_same_guids"] = bulkBefore.ActiveGuids.SequenceEqual(bulkUnloaded.ActiveGuids)
                && bulkBefore.ActiveGuids.SequenceEqual(bulkBack.ActiveGuids),
            ["bulk_dur_while_unloaded"] = bulkDurWhileUnloaded,
            ["mix_stack_after"] = mixStackAfter,
            ["bulk_dur_after"] = bulkDurAfter,
        });
    }
}
