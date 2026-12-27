// SPDX-License-Identifier: MIT
// Lab probe for players.buff-room: defines 163 Buff-slot clones (hidden unsaved, visible unsaved,
// visible saved, hidden saved, short-lived, and death-retained) and exposes /bufflab commands that
// report structured KIND {json} lines + DONE for both 33.37 (16 slots) and 33.38 (128 slots).
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Kiln;

namespace BuffRoomLab;

public sealed class BuffRoomLabMod : Mod
{
    private const string BaseHidHealth = "0x1b940242";   // Paw's Touch: Buff slot, +25 MaxHealth
    private const string BaseVisUnsaved = "0xd98a51cb";  // Shroud Resistance: Buff slot, visible, unsaved, hideDurationInUi
    private const string BaseSavStamina = "0x3cac43b2";  // Flask of the Fell: Buff slot, saved, +20 MaxStamina
    private const string BaseHidSaved = "0x7b138a15";    // Stock hidden + saved Buff slot

    private const int HidCount = 64;
    private const int VisCount = 54;
    private const int SavCount = 40;
    private const int HidSavCount = 2;
    private const int ShortCount = 2;
    private const int KeepCount = 1;

    private const int HidStart = 0;
    private const int VisStart = HidStart + HidCount;        // 64
    private const int SavStart = VisStart + VisCount;        // 118
    private const int HidSavStart = SavStart + SavCount;     // 158
    private const int ShortStart = HidSavStart + HidSavCount;// 160
    private const int KeepStart = ShortStart + ShortCount;   // 162
    private const int TotalClones = KeepStart + KeepCount;   // 163

    private const int BuffContainerMinBytes = 472;
    private const int GenericBuffOffset = 48;    // 0x30: StaticArray<BuffInstance, 16>
    private const int GenericDebuffOffset = 240; // 0xf0: StaticArray<BuffInstance, 16>
    private const int BuffRowStride = 12;        // u32 entity, u32 type, u8 cleansed
    private const int PhysicalSlots = 16;

    private static readonly Guid HasBuffProgramGuid = new("b0ff3338-0000-4000-8000-00000000cafe");
    private const uint HasBuffNativeHash = 0x9866d55a; // hasBuff(buffType, entity) -> bool

    private sealed record CloneDef(
        int Index,
        string Pool,
        Guid Guid,
        uint Id,
        string Name,
        string DisplayName,
        bool Hidden,
        bool Saved,
        bool DespawnOnDeath,
        int HealthBonus,
        int StaminaBonus);

    private sealed class WatchCounts
    {
        public int Gained;
        public int EndedExpired;
        public int EndedRemoved;
        public int EndedTargetGone;
    }

    private readonly List<CloneDef> _clones = new(TotalClones);
    private readonly Dictionary<uint, CloneDef> _byId = new(TotalClones);
    private readonly Dictionary<uint, WatchCounts> _watch = new();
    private readonly Dictionary<uint, (int HealthMax, int StaminaMax)> _baselines = new();
    private int _definedOk;
    private int _registeredOnReady;
    private bool _hasBuffRegistered;

    public override void OnLoad()
    {
        DefineClones();
        Content.OnReady(_ => OnContentReady());
        Events.On<BuffGainedEvent>(OnBuffGained);
        Events.On<BuffEndedEvent>(OnBuffEnded);
        Commands.Register("bufflab", OnCommand,
            usage: "<caps|snapshot|apply|apply-stock|remove-stock|use-item|hasbuff|test-expiry|remove-one|test-death|clear-all|pace|prep-save> ...",
            description: "Buff slot room lab probe commands");
    }

    private void DefineClones()
    {
        if (!Content.GameDataAvailable)
        {
            Log.Warn("buff-room-lab: Content.GameDataAvailable is false at OnLoad");
            return;
        }
        int idx = 0;
        void AddPool(string pool, int count, string baseId, bool hidden, bool saved, bool hideDuration, bool despawnOnDeath,
            int lifetimeSec, int hpBonus, int stamBonus, string namePrefix, string dispPrefix)
        {
            for (int i = 0; i < count; i++, idx++)
            {
                var guid = Guid.Parse($"b0ff3338-0000-4000-8000-{idx:x12}");
                var id = Abilities.IdOf(guid);
                var name = $"{namePrefix}_{i:D2}";
                var disp = $"{dispPrefix} {i:D2}";
                var fields = new Dictionary<string, JsonNode?>
                {
                    ["defaultLifeTime"] = JsonValue.Create(lifetimeSec),
                    ["hideInUi"] = JsonValue.Create(hidden),
                    ["isSaved"] = JsonValue.Create(saved),
                    ["hideDurationInUi"] = JsonValue.Create(hideDuration),
                    ["despawnOnDeath"] = JsonValue.Create(despawnOnDeath),
                };
                try
                {
                    Content.Buffs.Define(new GameDataClone
                    {
                        Guid = guid,
                        Name = name,
                        DisplayName = disp,
                        Base = baseId,
                        Fields = fields,
                    });
                    _definedOk++;
                }
                catch (Exception ex)
                {
                    Log.Warn($"buff-room-lab: define {name} failed: {ex.Message}");
                }
                var def = new CloneDef(idx, pool, guid, id, name, disp, hidden, saved, despawnOnDeath, hpBonus, stamBonus);
                _clones.Add(def);
                _byId[id] = def;
            }
        }

        AddPool("hid", HidCount, BaseHidHealth, hidden: true, saved: false, hideDuration: true, despawnOnDeath: true,
            lifetimeSec: 600, hpBonus: 25, stamBonus: 0, "BRL_Hid", "Lab Hidden");
        AddPool("vis", VisCount, BaseVisUnsaved, hidden: false, saved: false, hideDuration: true, despawnOnDeath: true,
            lifetimeSec: 600, hpBonus: 0, stamBonus: 0, "BRL_Vis", "Lab Visible");
        AddPool("sav", SavCount, BaseSavStamina, hidden: false, saved: true, hideDuration: false, despawnOnDeath: true,
            lifetimeSec: 600, hpBonus: 0, stamBonus: 20, "BRL_Sav", "Lab Saved");
        AddPool("hidsav", HidSavCount, BaseHidSaved, hidden: true, saved: true, hideDuration: false, despawnOnDeath: true,
            lifetimeSec: 600, hpBonus: 0, stamBonus: 0, "BRL_HidSav", "Lab HiddenSaved");
        AddPool("short", ShortCount, BaseHidHealth, hidden: false, saved: false, hideDuration: false, despawnOnDeath: true,
            lifetimeSec: 3, hpBonus: 25, stamBonus: 0, "BRL_Short", "Lab Short");
        AddPool("keep", KeepCount, BaseHidHealth, hidden: false, saved: false, hideDuration: false, despawnOnDeath: false,
            lifetimeSec: 600, hpBonus: 25, stamBonus: 0, "BRL_KeepDeath", "Lab KeepDeath");
    }

    private void OnContentReady()
    {
        try
        {
            var ours = new HashSet<Guid>(_clones.Select(c => c.Guid));
            var entries = Content.Buffs.Definitions().Where(d => ours.Contains(d.Guid)).ToArray();
            _registeredOnReady = entries.Count(d => d.State == "registered" && !d.IsPlaceholder);
            var firstErr = entries.FirstOrDefault(d => d.Error != null)?.Error;
            var budget = Content.Buffs.GetBudget();
            var savedFlagOk = _clones.Count(c => Abilities.IsBuffSaved(c.Id) == c.Saved);
            var o = new JsonObject
            {
                ["defined"] = _definedOk,
                ["total"] = _clones.Count,
                ["registered"] = _registeredOnReady,
                ["saved_flag_match"] = savedFlagOk,
                ["def_budget_ok"] = budget.Ok,
                ["def_budget_cap"] = budget.Budget.Capacity,
                ["def_budget_used"] = budget.Budget.KilnUsed,
                ["first_error"] = firstErr,
            };
            Log.Info($"buff-room-lab: DEFS {o.ToJsonString()}");
        }
        catch (Exception ex)
        {
            Log.Warn($"buff-room-lab: OnContentReady check error: {ex.Message}");
        }
    }

    private WatchCounts WatchOf(EntityId e)
    {
        if (!_watch.TryGetValue(e.Value, out var w)) _watch[e.Value] = w = new WatchCounts();
        return w;
    }

    private void OnBuffGained(BuffGainedEvent e)
    {
        if (e.Slot == BuffSlots.Buff) WatchOf(e.Target).Gained++;
    }

    private void OnBuffEnded(BuffEndedEvent e)
    {
        if (e.Slot != BuffSlots.Buff) return;
        var w = WatchOf(e.Target);
        switch (e.Reason)
        {
            case BuffEndReason.Expired: w.EndedExpired++; break;
            case BuffEndReason.Removed: w.EndedRemoved++; break;
            case BuffEndReason.TargetGone: w.EndedTargetGone++; break;
        }
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        var player = ResolvePlayer(ctx);
        if (player.IsNone)
        {
            Log.Info($"buff-room-lab: FAILED no active player for '{verb}'");
            return;
        }
        _ = RunAsync(verb, ctx.Args, player);
    }

    private static EntityId ResolvePlayer(CommandContext ctx)
    {
        if (ctx.Source.IsPlayer && !ctx.Source.Player.IsNone) return ctx.Source.Player;
        return Players.All.FirstOrDefault(p => p.InGame && !p.Entity.IsNone)?.Entity ?? EntityId.None;
    }

    private async Task RunAsync(string verb, IReadOnlyList<string> args, EntityId player)
    {
        try
        {
            switch (verb)
            {
                case "caps":
                    DoCaps(player);
                    break;
                case "snapshot":
                    DoSnapshot(player, Arg(args, 1, "snap"));
                    break;
                case "apply":
                    await DoApply(player, Arg(args, 1, "hid"), IntArg(args, 2, 0), IntArg(args, 3, 1), Arg(args, 4, "apply"));
                    break;
                case "apply-stock":
                    await DoApplyStock(player, ParseHex(Arg(args, 1, "0")), Arg(args, 2, "stock"));
                    break;
                case "remove-stock":
                    await DoRemoveStock(player, Arg(args, 1, ""), Arg(args, 2, "remstock"));
                    break;
                case "use-item":
                    await DoUseItem(player, Arg(args, 1, ""), ParseHex(Arg(args, 2, "0")), Arg(args, 3, "useitem"));
                    break;
                case "hasbuff":
                    await DoHasBuff(player, Arg(args, 1, "hasbuff"));
                    break;
                case "test-expiry":
                    await DoTestExpiry(player, Arg(args, 1, "expiry"));
                    break;
                case "remove-one":
                    await DoRemoveOne(player, Arg(args, 1, "banked"), Arg(args, 2, "removeone"));
                    break;
                case "test-death":
                    await DoTestDeath(player, Arg(args, 1, "death"));
                    break;
                case "clear-all":
                    await DoClearAll(player, Arg(args, 1, "clearall"));
                    break;
                case "pace":
                    await DoPace(player, Arg(args, 1, "pace"));
                    break;
                case "prep-save":
                    await DoPrepSave(player, Arg(args, 1, "prepsave"));
                    break;
                default:
                    Log.Info($"buff-room-lab: FAILED unknown verb '{verb}'");
                    return;
            }
            Log.Info("buff-room-lab: DONE");
        }
        catch (Exception ex)
        {
            Log.Info($"buff-room-lab: FAILED {verb}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string Arg(IReadOnlyList<string> args, int i, string fallback) => i < args.Count ? args[i] : fallback;
    private static int IntArg(IReadOnlyList<string> args, int i, int fallback) =>
        i < args.Count && int.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    private static uint ParseHex(string s)
    {
        var clean = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
        return uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private async Task Steps(int n)
    {
        for (int i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private (int HealthMax, int StaminaMax) EnsureBaseline(EntityId player)
    {
        if (_baselines.TryGetValue(player.Value, out var b)) return b;
        var hp = Combat.TryGetHealth(player, out var h) ? h.Max : 0;
        var stam = Kiln.Attributes.Get(player, GameAttribute.Stamina)?.Max ?? 0;
        b = (hp, stam);
        _baselines[player.Value] = b;
        return b;
    }

    // ---- raw BuffContainer + Abilities.BuffsOf + GetSlotBudget (by reflection) ----

    private sealed record PhysicalWindow(
        bool Readable,
        int ByteLength,
        int Occupied,
        int TypesNonZero,
        int Cleansed,
        int DebuffOccupied,
        HashSet<uint> TypeIds,
        List<uint> OrderedIds);

    private static PhysicalWindow ReadPhysicalWindow(EntityId player)
    {
        var bytes = World.ReadBytes(player, "BuffContainer");
        if (bytes is null || bytes.Length < BuffContainerMinBytes)
            return new PhysicalWindow(false, bytes?.Length ?? 0, 0, 0, 0, 0, [], []);
        int occ = 0, types = 0, cleansed = 0, debuffOcc = 0;
        var set = new HashSet<uint>();
        var list = new List<uint>();
        for (int i = 0; i < PhysicalSlots; i++)
        {
            int off = GenericBuffOffset + i * BuffRowStride;
            uint ent = BitConverter.ToUInt32(bytes, off);
            uint tid = BitConverter.ToUInt32(bytes, off + 4);
            byte cln = bytes[off + 8];
            if (ent != 0) occ++;
            if (tid != 0)
            {
                types++;
                set.Add(tid);
                list.Add(tid);
            }
            if (cln != 0) cleansed++;
        }
        for (int i = 0; i < PhysicalSlots; i++)
        {
            int off = GenericDebuffOffset + i * BuffRowStride;
            uint ent = BitConverter.ToUInt32(bytes, off);
            if (ent != 0) debuffOcc++;
        }
        return new PhysicalWindow(true, bytes.Length, occ, types, cleansed, debuffOcc, set, list);
    }

    private static JsonObject ReadSlotBudgetByReflection(EntityId player)
    {
        var o = new JsonObject
        {
            ["present"] = false,
            ["capacity"] = 0,
            ["used"] = 0,
            ["window_used"] = 0,
            ["bank_used"] = 0,
        };
        try
        {
            var reg = Content.Buffs;
            var mi = reg.GetType().GetMethod("GetSlotBudget", BindingFlags.Public | BindingFlags.Instance, null, [typeof(EntityId)], null);
            if (mi is null) return o;
            var res = mi.Invoke(reg, [player]);
            o["present"] = true;
            if (res is null)
            {
                o["null_result"] = true;
                return o;
            }
            o["type"] = res.GetType().Name;
            var props = new JsonObject();
            ExtractProps(res, props, o, depth: 0);
            o["props"] = props;
        }
        catch (Exception ex)
        {
            o["error"] = $"{ex.GetType().Name}: {ex.InnerException?.Message ?? ex.Message}";
        }
        return o;
    }

    private static void ExtractProps(object obj, JsonObject bag, JsonObject top, int depth)
    {
        if (depth > 2) return;
        foreach (var p in obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0) continue;
            object? val;
            try { val = p.GetValue(obj); }
            catch { continue; }
            var key = p.Name;
            var lower = key.ToLowerInvariant();
            if (val is null)
            {
                bag[key] = null;
            }
            else if (val is bool b)
            {
                bag[key] = b;
                if (lower is "active" or "ok" or "available" or "expanded" or "authoritative" or "windowfull")
                    top[lower] = b;
            }
            else if (val is int or uint or long or ulong or short or ushort or byte or sbyte)
            {
                long n = Convert.ToInt64(val, CultureInfo.InvariantCulture);
                bag[key] = n;
                if (lower is "capacity" or "effectivecapacity") top["capacity"] = n;
                else if (lower is "used") top["used"] = n;
                else if (lower is "free") top["free"] = n;
                else if (lower is "windowused" or "windowoccupied") top["window_used"] = n;
                else if (lower is "windowfree") top["window_free"] = n;
                else if (lower is "bankused" or "bankoccupied") top["bank_used"] = n;
                else if (lower is "saved" or "savedcount") top["saved"] = n;
                else if (lower is "savedover" or "savedoverflow") top["saved_over"] = n;
            }
            else if (val is double or float)
            {
                bag[key] = Math.Round(Convert.ToDouble(val, CultureInfo.InvariantCulture), 3);
            }
            else if (val is string s)
            {
                bag[key] = s;
                if (lower is "reason") top["reason"] = s;
            }
            else if (val.GetType().IsEnum)
            {
                bag[key] = val.ToString();
                if (lower is "status" or "reason") top[lower] = val.ToString();
            }
            else if (val is ICollection col)
            {
                bag[key + "_count"] = col.Count;
                if (lower is "holders" or "rows" or "entries") top["holders_count"] = col.Count;
            }
            else if (val is IEnumerable en)
            {
                int cnt = 0;
                foreach (var _ in en) cnt++;
                bag[key + "_count"] = cnt;
                if (lower is "holders" or "rows" or "entries") top["holders_count"] = cnt;
            }
            else
            {
                var nested = new JsonObject();
                ExtractProps(val, nested, top, depth + 1);
                bag[key] = nested;
            }
        }
    }

    private JsonObject BuildSnapshot(EntityId player, string tag)
    {
        var (baseHp, baseStam) = EnsureBaseline(player);
        var allBuffs = Abilities.BuffsOf(player);
        var generic = allBuffs.Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var psGeneric = PlayerStates.BuffsOf(player).Count(b => string.Equals(b.Slot, "Buff", StringComparison.OrdinalIgnoreCase));
        var phys = ReadPhysicalWindow(player);
        var hp = Combat.TryGetHealth(player, out var h) ? h : default;
        var stam = Kiln.Attributes.Get(player, GameAttribute.Stamina);
        int hpDelta = hp.Max - baseHp;
        int stamDelta = (stam?.Max ?? baseStam) - baseStam;

        int expHp = 0, expStam = 0;
        int countHid = 0, countVis = 0, countSav = 0, countHidSav = 0, countShort = 0, countKeep = 0, countOther = 0;
        foreach (var b in generic)
        {
            if (_byId.TryGetValue(b.Id, out var d))
            {
                expHp += d.HealthBonus;
                expStam += d.StaminaBonus;
                switch (d.Pool)
                {
                    case "hid": countHid++; break;
                    case "vis": countVis++; break;
                    case "sav": countSav++; break;
                    case "hidsav": countHidSav++; break;
                    case "short": countShort++; break;
                    case "keep": countKeep++; break;
                }
            }
            else countOther++;
        }

        var w = WatchOf(player);
        return new JsonObject
        {
            ["tag"] = tag,
            ["entity"] = player.Value,
            ["buff_count"] = generic.Length,
            ["ps_buff_count"] = psGeneric,
            ["all_slots_count"] = allBuffs.Count,
            ["phys_readable"] = phys.Readable,
            ["phys_occupied"] = phys.Occupied,
            ["phys_types"] = phys.TypesNonZero,
            ["phys_cleansed"] = phys.Cleansed,
            ["phys_free"] = Math.Max(0, PhysicalSlots - phys.Occupied),
            ["bank_est"] = Math.Max(0, generic.Length - phys.Occupied),
            ["debuff_occupied"] = phys.DebuffOccupied,
            ["pool_hid"] = countHid,
            ["pool_vis"] = countVis,
            ["pool_sav"] = countSav,
            ["pool_hidsav"] = countHidSav,
            ["pool_short"] = countShort,
            ["pool_keep"] = countKeep,
            ["pool_other"] = countOther,
            ["health_current"] = hp.Current,
            ["health_max"] = hp.Max,
            ["health_dead"] = hp.Dead,
            ["base_health_max"] = baseHp,
            ["health_delta"] = hpDelta,
            ["expected_health_delta"] = expHp,
            ["stamina_max"] = stam?.Max ?? 0,
            ["base_stamina_max"] = baseStam,
            ["stamina_delta"] = stamDelta,
            ["expected_stamina_delta"] = expStam,
            ["stats_match"] = hpDelta == expHp && stamDelta == expStam,
            ["watch_gained"] = w.Gained,
            ["watch_expired"] = w.EndedExpired,
            ["watch_removed"] = w.EndedRemoved,
            ["slot_budget"] = ReadSlotBudgetByReflection(player),
        };
    }

    // ---- command handlers ----

    private void DoCaps(EntityId player)
    {
        var (baseHp, baseStam) = EnsureBaseline(player);
        var expCap = Capabilities.Get("gamedata.expanded_buff_slots");
        var budCap = Capabilities.Get("gamedata.buff_slot_budget");
        var defBudget = Content.Buffs.GetBudget();
        var o = new JsonObject
        {
            ["entity"] = player.Value,
            ["expanded_buff_slots"] = expCap.State.ToString(),
            ["expanded_buff_slots_reason"] = expCap.Reason.ToString(),
            ["expanded_buff_slots_text"] = expCap.ReasonText,
            ["buff_slot_budget"] = budCap.State.ToString(),
            ["buff_slot_budget_reason"] = budCap.Reason.ToString(),
            ["defs_defined"] = _definedOk,
            ["defs_registered"] = _registeredOnReady,
            ["def_budget_cap"] = defBudget.Budget.Capacity,
            ["def_budget_used"] = defBudget.Budget.KilnUsed,
            ["base_health_max"] = baseHp,
            ["base_stamina_max"] = baseStam,
            ["slot_budget"] = ReadSlotBudgetByReflection(player),
        };
        Log.Info($"buff-room-lab: CAPS {o.ToJsonString()}");
    }

    private void DoSnapshot(EntityId player, string tag)
    {
        var snap = BuildSnapshot(player, tag);
        if (tag == "after_save40")
        {
            snap["live_ids"] = string.Join(",", Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).Select(b => b.Id.ToString("x8")));
            snap["window_ids"] = string.Join(",", ReadPhysicalWindow(player).OrderedIds.Select(id => id.ToString("x8")));
        }
        Log.Info($"buff-room-lab: SNAP {snap.ToJsonString()}");
    }

    private List<CloneDef> PoolSlice(string pool, int start, int count)
    {
        List<CloneDef> src = pool.ToLowerInvariant() switch
        {
            "hid" => _clones.GetRange(HidStart, HidCount),
            "vis" => _clones.GetRange(VisStart, VisCount),
            "sav" => _clones.GetRange(SavStart, SavCount),
            "hidsav" => _clones.GetRange(HidSavStart, HidSavCount),
            "short" => _clones.GetRange(ShortStart, ShortCount),
            "keep" => _clones.GetRange(KeepStart, KeepCount),
            // 64 hid + 54 vis + 10 sav = 128 distinct clones with P = 10 <= 15 saved rows
            "mix128" => [.. _clones.GetRange(HidStart, HidCount), .. _clones.GetRange(VisStart, VisCount), .. _clones.GetRange(SavStart, 10)],
            "all" => _clones,
            _ => throw new ArgumentException($"unknown pool '{pool}'"),
        };
        if (start < 0 || count < 0 || start + count > src.Count)
            throw new ArgumentOutOfRangeException(nameof(count), $"pool '{pool}' has {src.Count} clones, asked [{start}..{start + count})");
        return src.GetRange(start, count);
    }

    private async Task DoApply(EntityId player, string pool, int start, int count, string tag)
    {
        EnsureBaseline(player);
        var slice = PoolSlice(pool, start, count);
        int appliedCalls = 0;
        for (int i = 0; i < slice.Count; i++)
        {
            await Abilities.ApplyBuff(player, slice[i].Guid);
            appliedCalls++;
            if ((i + 1) % 8 == 0) await Context.Scheduler.NextTick();
        }
        await Steps(12);
        var snap = BuildSnapshot(player, tag);
        var presentIds = new HashSet<uint>(Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).Select(b => b.Id));
        int presentOfReq = slice.Count(c => presentIds.Contains(c.Id));
        var last = slice.Count > 0 ? slice[^1] : null;
        snap["pool"] = pool;
        snap["requested"] = count;
        snap["apply_calls"] = appliedCalls;
        snap["present_of_requested"] = presentOfReq;
        snap["last_name"] = last?.DisplayName ?? "";
        snap["last_id"] = last is not null ? $"0x{last.Id:x8}" : "";
        snap["last_applied_present"] = last is not null && presentIds.Contains(last.Id);
        Log.Info($"buff-room-lab: APPLY {snap.ToJsonString()}");
    }

    private async Task DoApplyStock(EntityId player, uint buffId, string tag)
    {
        EnsureBaseline(player);
        var before = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var hadBefore = before.Any(b => b.Id == buffId);
        await Abilities.ApplyBuffById(player, buffId);
        await Steps(12);
        var after = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var phys = ReadPhysicalWindow(player);
        var snap = BuildSnapshot(player, tag);
        snap["stock_id"] = $"0x{buffId:x8}";
        snap["is_saved"] = Abilities.IsBuffSaved(buffId);
        snap["had_before"] = hadBefore;
        snap["buff_present"] = after.Any(b => b.Id == buffId);
        snap["phys_has_buff"] = phys.TypeIds.Contains(buffId);
        snap["count_before"] = before.Length;
        Log.Info($"buff-room-lab: STOCK_APPLY {snap.ToJsonString()}");
    }

    private async Task DoRemoveStock(EntityId player, string hexList, string tag)
    {
        var ids = hexList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseHex).Where(x => x != 0).ToArray();
        int removed = 0;
        foreach (var id in ids)
        {
            var r = await Abilities.RemoveBuff(player, id);
            if (r.Ok) removed++;
        }
        await Steps(12);
        var snap = BuildSnapshot(player, tag);
        snap["asked"] = ids.Length;
        snap["removed"] = removed;
        Log.Info($"buff-room-lab: REMOVE_STOCK {snap.ToJsonString()}");
    }

    private async Task DoUseItem(EntityId player, string itemName, uint expectedBuffId, string tag)
    {
        EnsureBaseline(player);
        var info = Items.Lookup(itemName) ?? throw new ArgumentException($"unknown item '{itemName}'");
        var invBefore = Items.Read(player) ?? throw new InvalidOperationException("no inventory");
        int countBefore = invBefore.Slots.Where(s => !s.IsEmpty && s.Item == info.Id).Sum(s => s.Count);
        var slot = invBefore.Slots.FirstOrDefault(s => !s.IsEmpty && s.Item == info.Id && s.Count > 0);
        if (slot is null) throw new InvalidOperationException($"player has no {itemName}");

        var buffCountBefore = Abilities.BuffsOf(player).Count(b => b.IsIn(BuffSlots.Buff));
        var useRes = ItemUseResult.NotReady;
        int tries = 0;
        var sw = Stopwatch.StartNew();
        while (useRes is ItemUseResult.NotReady or ItemUseResult.Busy && sw.Elapsed.TotalSeconds < 12)
        {
            useRes = Abilities.UseItem(player, slot.Slot);
            tries++;
            if (useRes is ItemUseResult.NotReady or ItemUseResult.Busy) await Context.Scheduler.NextTick();
        }
        // Consumable action sequences take ~0.5-1.5 s to reach ApplyBuffEvent and consume.
        await Steps(90);

        var invAfter = Items.Read(player);
        int countAfter = invAfter?.Slots.Where(s => !s.IsEmpty && s.Item == info.Id).Sum(s => s.Count) ?? -1;
        var genericAfter = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var phys = ReadPhysicalWindow(player);
        var snap = BuildSnapshot(player, tag);
        snap["item"] = itemName;
        snap["expected_buff_id"] = $"0x{expectedBuffId:x8}";
        snap["use_result"] = useRes.ToString();
        snap["use_tries"] = tries;
        snap["item_count_before"] = countBefore;
        snap["item_count_after"] = countAfter;
        snap["item_consumed"] = countBefore - countAfter;
        snap["buff_count_before"] = buffCountBefore;
        snap["buff_present"] = expectedBuffId != 0 && genericAfter.Any(b => b.Id == expectedBuffId);
        snap["phys_has_buff"] = expectedBuffId != 0 && phys.TypeIds.Contains(expectedBuffId);
        Log.Info($"buff-room-lab: USE_ITEM {snap.ToJsonString()}");
    }

    // ---- hasBuff VM probe ----

    private void EnsureHasBuffProgram()
    {
        if (_hasBuffRegistered && Abilities.Programs.Info(Abilities.Programs.IdOf(HasBuffProgramGuid)) is not null)
            return;
        const uint hBuff = 0xFFFF0000, hTarget = 0xFFFF0001, hHas = 0xFFFF0002, hDone = 0xFFFF0003;
        uint[] code =
        [
            11, hTarget, 11, hBuff,          // args[1] Target, args[0] Buff
            19, 0x6b696c11, HasBuffNativeHash, // ECALL hasBuff -> pushes 0 or 1
            24, hHas,                        // GSTORE Has::value
            13, 24, hDone,                   // ICONST1, GSTORE Done::value
            .. Enumerable.Repeat(28u, 30),   // RVM x30 so our mod reads variables
            29, 30,                          // DSELF, HALT
        ];
        (string Name, uint Type, int Size)[] vars =
        [
            ("Buff::value", 0x305916d9, 16),
            ("Target::value", 0x737c8f86, 4),
            ("Has::value", 0xc894953d, 1),
            ("Done::value", 0xc894953d, 1),
        ];
        var blob = BuildProgramBlob(HasBuffProgramGuid, code, [30], vars);
        Abilities.Programs.Register(blob);
        _hasBuffRegistered = true;
    }

    private static uint Fnv1a(ReadOnlySpan<byte> data)
    {
        uint h = 0x811c9dc5u;
        foreach (var b in data) { h ^= b; h *= 0x01000193u; }
        return h;
    }

    private static byte[] BuildProgramBlob(Guid guid, uint[] code, uint[] shutdown, (string Name, uint Type, int Size)[] vars)
    {
        var names = vars.Select(v => Encoding.UTF8.GetBytes(v.Name)).ToArray();
        int dataSize = vars.Sum(v => v.Size);
        int codeOff = 64;
        int shutOff = codeOff + code.Length * 4;
        int layoutOff = shutOff + shutdown.Length * 4;
        int namesOff = layoutOff + vars.Length * 24;
        int dataOff = namesOff + names.Sum(n => n.Length);
        var b = new byte[(dataOff + dataSize + 3) & ~3];
        var g = guid.ToByteArray();
        BitConverter.GetBytes(Fnv1a(g)).CopyTo(b, 0);
        g.CopyTo(b, 4);
        BitConverter.GetBytes((ushort)256).CopyTo(b, 0x14);
        void Arr(int field, int target, int count)
        {
            BitConverter.GetBytes(count == 0 ? 0 : target - field).CopyTo(b, field);
            BitConverter.GetBytes(count).CopyTo(b, field + 4);
        }
        Arr(0x18, codeOff, code.Length);
        Arr(0x20, shutOff, shutdown.Length);
        Arr(0x28, layoutOff, vars.Length);
        Arr(0x30, dataOff, dataSize);
        for (int i = 0; i < code.Length; i++) BitConverter.GetBytes(code[i]).CopyTo(b, codeOff + i * 4);
        for (int i = 0; i < shutdown.Length; i++) BitConverter.GetBytes(shutdown[i]).CopyTo(b, shutOff + i * 4);
        int nameAt = namesOff, dataAt = 0;
        for (int i = 0; i < vars.Length; i++)
        {
            int e = layoutOff + i * 24;
            BitConverter.GetBytes(Fnv1a(names[i])).CopyTo(b, e);
            BitConverter.GetBytes(vars[i].Type).CopyTo(b, e + 8);
            BitConverter.GetBytes((ushort)vars[i].Size).CopyTo(b, e + 12);
            BitConverter.GetBytes((ushort)dataAt).CopyTo(b, e + 14);
            BitConverter.GetBytes(nameAt - (e + 16)).CopyTo(b, e + 16);
            BitConverter.GetBytes(names[i].Length).CopyTo(b, e + 20);
            names[i].CopyTo(b, nameAt);
            nameAt += names[i].Length;
            dataAt += vars[i].Size;
        }
        return b;
    }

    private async Task<(bool Done, bool Has)> RunHasBuffVm(EntityId player, Guid buffGuid)
    {
        EnsureHasBuffProgram();
        var pos = World.Position(player) ?? throw new InvalidOperationException("player has no position");
        var e = await Abilities.RunProgram(HasBuffProgramGuid, pos, new ImpactOptions
        {
            Root = player,
            Configs = new ImpactConfigs { ["Buff"] = buffGuid, ["Target"] = player },
            Tag = "buff-room-hasbuff",
        });
        try
        {
            for (int i = 0; i < 30; i++)
            {
                await Context.Scheduler.NextTick();
                var raw = World.ReadBytes(e, "Impact");
                if (raw is { Length: >= 24 })
                {
                    uint iid = BitConverter.ToUInt32(raw, 20);
                    if (iid != 0 && Abilities.Instance(iid) is { Alive: true } inst && inst.GetBool("Done") == true)
                        return (true, inst.GetBool("Has") == true);
                }
            }
            return (false, false);
        }
        finally
        {
            if (World.Exists(e))
            {
                try { Spawn.Destroy(e); } catch { }
            }
        }
    }

    private async Task DoHasBuff(EntityId player, string tag)
    {
        var generic = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var phys = ReadPhysicalWindow(player);
        var activeIds = new HashSet<uint>(generic.Select(b => b.Id));

        var physClone = _clones.FirstOrDefault(c => activeIds.Contains(c.Id) && phys.TypeIds.Contains(c.Id));
        var bankClone = _clones.FirstOrDefault(c => activeIds.Contains(c.Id) && !phys.TypeIds.Contains(c.Id));
        var absentClone = _clones.FirstOrDefault(c => !activeIds.Contains(c.Id));

        var physRes = physClone is not null ? await RunHasBuffVm(player, physClone.Guid) : (false, false);
        var bankRes = bankClone is not null ? await RunHasBuffVm(player, bankClone.Guid) : (false, false);
        var absRes = absentClone is not null ? await RunHasBuffVm(player, absentClone.Guid) : (false, false);

        var o = new JsonObject
        {
            ["tag"] = tag,
            ["buff_count"] = generic.Length,
            ["phys_occupied"] = phys.Occupied,
            ["phys_found"] = physClone is not null,
            ["phys_name"] = physClone?.Name ?? "",
            ["phys_vm_done"] = physRes.Item1,
            ["phys_vm_has"] = physRes.Item2,
            ["banked_found"] = bankClone is not null,
            ["banked_name"] = bankClone?.Name ?? "",
            ["banked_vm_done"] = bankRes.Item1,
            ["banked_vm_has"] = bankRes.Item2,
            ["absent_found"] = absentClone is not null,
            ["absent_vm_done"] = absRes.Item1,
            ["absent_vm_has"] = absRes.Item2,
        };
        Log.Info($"buff-room-lab: HASBUFF {o.ToJsonString()}");
    }

    private async Task DoTestExpiry(EntityId player, string tag)
    {
        EnsureBaseline(player);
        var shortDef = _clones[ShortStart];
        var hpBefore = Combat.TryGetHealth(player, out var h0) ? h0.Max : 0;
        var countBefore = Abilities.BuffsOf(player).Count(b => b.IsIn(BuffSlots.Buff));
        var watchExpBefore = WatchOf(player).EndedExpired;

        await Abilities.ApplyBuff(player, shortDef.Guid);
        await Steps(8);

        var hpWith = Combat.TryGetHealth(player, out var h1) ? h1.Max : 0;
        var buffsWith = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var physWith = ReadPhysicalWindow(player);
        bool appliedPresent = buffsWith.Any(b => b.Id == shortDef.Id);
        bool appliedInPhys = physWith.TypeIds.Contains(shortDef.Id);

        int waitedTicks = 0;
        bool expired = false;
        if (appliedPresent)
        {
            for (int t = 1; t <= 420; t++)
            {
                await Context.Scheduler.NextTick();
                waitedTicks = t;
                if (!Abilities.BuffsOf(player).Any(b => b.IsIn(BuffSlots.Buff) && b.Id == shortDef.Id))
                {
                    expired = true;
                    break;
                }
            }
            await Steps(8);
        }

        var hpAfter = Combat.TryGetHealth(player, out var h2) ? h2.Max : 0;
        var countAfter = Abilities.BuffsOf(player).Count(b => b.IsIn(BuffSlots.Buff));
        var watchExpDelta = WatchOf(player).EndedExpired - watchExpBefore;

        var o = new JsonObject
        {
            ["tag"] = tag,
            ["buff_name"] = shortDef.Name,
            ["count_before"] = countBefore,
            ["count_with"] = buffsWith.Length,
            ["count_after"] = countAfter,
            ["applied_present"] = appliedPresent,
            ["applied_in_phys"] = appliedInPhys,
            ["expired"] = expired,
            ["waited_ticks"] = waitedTicks,
            ["health_delta_apply"] = hpWith - hpBefore,
            ["health_delta_expire"] = hpAfter - hpWith,
            ["watch_expired_delta"] = watchExpDelta,
        };
        Log.Info($"buff-room-lab: EXPIRY {o.ToJsonString()}");
    }

    private async Task DoRemoveOne(EntityId player, string which, string tag)
    {
        EnsureBaseline(player);
        var generic = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var phys = ReadPhysicalWindow(player);
        var activeIds = new HashSet<uint>(generic.Select(b => b.Id));

        CloneDef? target = which.ToLowerInvariant() switch
        {
            "banked" => _clones.FirstOrDefault(c => activeIds.Contains(c.Id) && !phys.TypeIds.Contains(c.Id)),
            "physical" => _clones.FirstOrDefault(c => activeIds.Contains(c.Id) && phys.TypeIds.Contains(c.Id)),
            _ => _clones.FirstOrDefault(c => activeIds.Contains(c.Id)),
        };
        bool wasBanked = target is not null && !phys.TypeIds.Contains(target.Id);
        // On 33.37 (16 slots), no banked row exists; fall back to an active physical clone so the step still finishes cleanly.
        bool fallbackUsed = false;
        if (target is null)
        {
            target = _clones.LastOrDefault(c => activeIds.Contains(c.Id));
            fallbackUsed = target is not null;
        }
        var hpBefore = Combat.TryGetHealth(player, out var h0) ? h0.Max : 0;
        int countBefore = generic.Length;
        bool ok = false;
        string? reason = null;
        if (target is not null)
        {
            var r = await Abilities.RemoveBuff(player, target.Guid);
            ok = r.Ok;
            reason = r.Reason;
            await Steps(12);
        }
        var hpAfter = Combat.TryGetHealth(player, out var h1) ? h1.Max : 0;
        var after = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var physAfter = ReadPhysicalWindow(player);
        var o = new JsonObject
        {
            ["tag"] = tag,
            ["asked_which"] = which,
            ["target_name"] = target?.Name ?? "",
            ["was_banked"] = wasBanked,
            ["fallback_used"] = fallbackUsed,
            ["remove_ok"] = ok,
            ["remove_reason"] = reason,
            ["gone_from_buffs_of"] = target is not null && !after.Any(b => b.Id == target.Id),
            ["gone_from_phys"] = target is not null && !physAfter.TypeIds.Contains(target.Id),
            ["count_before"] = countBefore,
            ["count_after"] = after.Length,
            ["phys_after"] = physAfter.Occupied,
            ["health_delta"] = hpAfter - hpBefore,
            ["expected_health_delta"] = -(target?.HealthBonus ?? 0),
        };
        Log.Info($"buff-room-lab: REMOVE_ONE {o.ToJsonString()}");
    }

    private async Task DoTestDeath(EntityId player, string tag)
    {
        EnsureBaseline(player);
        var keepDef = _clones[KeepStart];
        await Abilities.ApplyBuff(player, keepDef.Guid);
        await Steps(12);

        var before = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var physBefore = ReadPhysicalWindow(player);
        bool keepBefore = before.Any(b => b.Id == keepDef.Id);
        int despawnableBefore = before.Count(b => _byId.TryGetValue(b.Id, out var d) && d.DespawnOnDeath);
        var hpMaxBefore = Combat.TryGetHealth(player, out var hb) ? hb.Max : 0;

        // Kill through Combat.Kill (and ensure health hits 0), then wait for death + despawn_link cleanup.
        var hit = await Combat.Kill(player);
        bool died = false;
        for (int i = 0; i < 60; i++)
        {
            await Context.Scheduler.NextTick();
            if (Combat.TryGetHealth(player, out var hc) && hc.Dead) { died = true; break; }
        }
        if (!died)
        {
            Combat.SetHealth(player, 0);
            for (int i = 0; i < 60; i++)
            {
                await Context.Scheduler.NextTick();
                if (Combat.TryGetHealth(player, out var hc) && hc.Dead) { died = true; break; }
            }
        }
        await Steps(25);

        var afterDeath = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var physAfterDeath = ReadPhysicalWindow(player);
        int despawnableRemaining = afterDeath.Count(b => _byId.TryGetValue(b.Id, out var d) && d.DespawnOnDeath);
        bool keepSurvived = afterDeath.Any(b => b.Id == keepDef.Id);

        // Revive the bot back to alive with full health so subsequent steps continue normally.
        Combat.Heal(player, Math.Max(hpMaxBefore, 10000));
        bool revived = false;
        for (int i = 0; i < 60; i++)
        {
            await Context.Scheduler.NextTick();
            if (Combat.TryGetHealth(player, out var hr) && !hr.Dead && hr.Current > 0) { revived = true; break; }
        }
        await Steps(10);
        var hFinal = Combat.TryGetHealth(player, out var hf) ? hf : default;

        var o = new JsonObject
        {
            ["tag"] = tag,
            ["before_count"] = before.Length,
            ["before_phys"] = physBefore.Occupied,
            ["despawnable_before"] = despawnableBefore,
            ["keep_before"] = keepBefore,
            ["hit_state"] = hit.State.ToString(),
            ["died"] = died,
            ["after_death_count"] = afterDeath.Length,
            ["after_death_phys"] = physAfterDeath.Occupied,
            ["despawnable_remaining"] = despawnableRemaining,
            ["keep_survived"] = keepSurvived,
            ["revived"] = revived,
            ["health_after_revive"] = hFinal.Current,
            ["health_max_after_revive"] = hFinal.Max,
        };
        Log.Info($"buff-room-lab: DEATH {o.ToJsonString()}");
    }

    private async Task DoClearAll(EntityId player, string tag)
    {
        EnsureBaseline(player);
        var before = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        var physBefore = ReadPhysicalWindow(player);
        var results = await Abilities.RemoveBuffs(player, BuffSlots.Buff);
        await Steps(15);
        var snap = BuildSnapshot(player, tag);
        snap["before_count"] = before.Length;
        snap["before_phys"] = physBefore.Occupied;
        snap["remove_total"] = results.Count;
        snap["remove_ok"] = results.Count(r => r.Ok);
        Log.Info($"buff-room-lab: CLEAR_ALL {snap.ToJsonString()}");
    }

    private async Task DoPace(EntityId player, string tag)
    {
        const int ticks = 120;
        var gaps = new double[ticks];
        await Context.Scheduler.NextTick();
        var sw = Stopwatch.StartNew();
        double prev = sw.Elapsed.TotalMilliseconds;
        for (int i = 0; i < ticks; i++)
        {
            await Context.Scheduler.NextTick();
            double now = sw.Elapsed.TotalMilliseconds;
            gaps[i] = now - prev;
            prev = now;
        }
        double elapsedMs = sw.Elapsed.TotalMilliseconds;
        Array.Sort(gaps);
        double meanMs = elapsedMs / ticks;
        double p95Ms = gaps[(int)(ticks * 0.95)];
        double stepsPerS = elapsedMs > 0 ? ticks / (elapsedMs / 1000.0) : 0.0;
        var genericCount = Abilities.BuffsOf(player).Count(b => b.IsIn(BuffSlots.Buff));
        var phys = ReadPhysicalWindow(player);
        var o = new JsonObject
        {
            ["tag"] = tag,
            ["ticks"] = ticks,
            ["elapsed_ms"] = Math.Round(elapsedMs, 1),
            ["mean_ms"] = Math.Round(meanMs, 2),
            ["p95_ms"] = Math.Round(p95Ms, 2),
            ["steps_per_s"] = Math.Round(stepsPerS, 1),
            ["buff_count"] = genericCount,
            ["phys_occupied"] = phys.Occupied,
        };
        Log.Info($"buff-room-lab: PACE {o.ToJsonString()}");
    }

    private async Task DoPrepSave(EntityId player, string tag)
    {
        EnsureBaseline(player);
        // Give and equip a Mana ring (leaves Health/Stamina baselines intact) + add XP, then apply 40 distinct saved buffs.
        bool ringEquipped = false;
        var ring = Items.Lookup("Ring_T1_Ring_of_Mana");
        if (ring is not null)
        {
            var g = await Items.Give(player, ring.Id, 1);
            if (g.Ok)
            {
                await Steps(4);
                var inv = Items.Read(player);
                var slot = inv?.Slots.FirstOrDefault(s => !s.IsEmpty && s.Item == ring.Id);
                if (slot is not null)
                {
                    var eq = await Items.Equip(player, slot.Slot, EquipmentSlot.Ring0);
                    ringEquipped = eq.Ok;
                }
            }
        }
        var xpRes = await Progression.AddExperience(player, 25);
        var prog = Progression.Get(player);

        // CaptureOne looks IDs up in the original collection. Mix in all 16 long-lived,
        // directly applicable saved Buff kinds from this profile. Apply them last to
        // exercise the bank when the physical window is already full of saved clones.
        uint[] stock = [
            0xde2de3b3, 0xfa042af9, 0x3cac43b2, 0xff24634f, 0xf7393647, 0xc26f2842, 0x0b51e53b, 0x0c3b5440,
            0x1b940242, 0x5aace7e1, 0x0dd40c8d, 0x0463854b, 0xd43acc37, 0xd33eb1c0, 0xa716ed11, 0x6e96c17b
        ];
        var savSlice = PoolSlice("sav", 0, SavCount - stock.Length);
        for (int i = 0; i < savSlice.Count; i++)
        {
            await Abilities.ApplyBuff(player, savSlice[i].Guid);
            if ((i + 1) % 8 == 0) await Context.Scheduler.NextTick();
        }
        foreach (var id in stock) await Abilities.ApplyBuffById(player, id);
        await Steps(15);

        var snap = BuildSnapshot(player, tag);
        snap["stock_ids"] = string.Join(",", stock.Select(id => id.ToString("x8")));
        var generic = Abilities.BuffsOf(player).Where(b => b.IsIn(BuffSlots.Buff)).ToArray();
        snap["saved_active"] = generic.Count(b => Abilities.IsBuffSaved(b.Id));
        snap["window_ids"] = string.Join(",", ReadPhysicalWindow(player).OrderedIds.Select(id => id.ToString("x8")));
        snap["live_ids"] = string.Join(",", generic.Select(b => b.Id.ToString("x8")));
        snap["ring_equipped"] = ringEquipped;
        snap["xp_ok"] = xpRes.Ok;
        snap["xp_now"] = prog?.Experience ?? 0;
        snap["level_now"] = prog?.Level ?? 0;
        Log.Info($"buff-room-lab: PREP_SAVE {snap.ToJsonString()}");
    }
}
