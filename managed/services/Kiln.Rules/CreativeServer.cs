// SPDX-License-Identifier: MIT
// The server half of the creative menu: who may do what, and doing it. Runs on the server's tick thread (a dedicated
// server, or a game hosting its world).
namespace Kiln;

/// <summary>
/// Creative mode's tools beyond the rules: taking items from the game's catalogue, the time of day and the day and
/// night cycle. The same checks serve the creative menu, <c>/creative give|time|cycle</c> and remote tools. Tick thread.
/// </summary>
[ServerOnly]
public static class CreativeTools
{
    /// <summary>Items one request may give at most.</summary>
    public const int MaxGive = 9999;

    internal const uint SkillPointItemId = 4071457557u;

    /// <summary>Whether <paramref name="player"/> may take items: creative mode is on for them (which only an admin can
    /// turn on), and this build can give items.</summary>
    public static bool CanGive(EntityId player) => Creative.IsOn(player) && ItemsReady();

    /// <summary>Whether <paramref name="player"/> may change the world's time: they have the creative permission
    /// (<see cref="Creative.PermissionNode"/>; admins, a hosted world's host).</summary>
    public static bool MayChangeTime(EntityId player) => HasPermission(player);

    /// <summary>Gives <paramref name="count"/> of <paramref name="item"/> to the player, as a stack the game makes
    /// (gear with a level and rarity when given). Refused (Ok false) unless <see cref="CanGive"/>; the server's catalogue
    /// decides what exists.</summary>
    [TickThreadOnly]
    public static Task<CreativeResult> Give(EntityId player, ItemId item, int count = 1, int? level = null, ItemRarity? rarity = null) =>
        Give(player, item, count, level, rarity, upgrades: 0, gemSlot: false);

    /// <summary>As <see cref="Give(EntityId, ItemId, int, int?, ItemRarity?)"/>, for gear also with
    /// <paramref name="upgrades"/> of its upgrades unlocked (5: all; each raises the level by 1, as at the workbench) and,
    /// for a weapon, an empty gem slot (<paramref name="gemSlot"/>) when the game's roll gave none. Both need
    /// <see cref="Items.GearOptionsAvailable"/>; without it they are refused.</summary>
    [TickThreadOnly]
    public static Task<CreativeResult> Give(EntityId player, ItemId item, int count, int? level, ItemRarity? rarity, int upgrades,
        bool gemSlot) => Give(player, item, count, level, rarity, upgrades, gemSlot, slot: null);

    /// <summary>As above, into <paramref name="slot"/> of the player's own backpack first (the creative menu's backpack
    /// grid); the rest goes where the game puts it. A slot outside the player's backpack is refused.</summary>
    [TickThreadOnly]
    public static async Task<CreativeResult> Give(EntityId player, ItemId item, int count, int? level, ItemRarity? rarity, int upgrades,
        bool gemSlot, SlotId? slot)
    {
        Game.AssertTickThread();
        if (GiveRefusal(player, item, count, level, rarity, upgrades, gemSlot, out var found) is { } refused)
            return new(false, Creative.IsOn(player), refused);
        var info = found!;
        var skillPoints = item.Value == SkillPointItemId;
        if (!skillPoints && slot is { } sl && ValidateSlot(BackpackSlots(player), sl, info) is { } slotError) return new(false, true, slotError);
        if (!Gives.TryEnter(player, Environment.TickCount64, out var ticket)) return new(false, true, "Wait for your previous take, then try again.");
        var name = NameOf(player);  // continuations without a mod scheduler may run off the tick thread
        try
        {
            Gear? gear = info.IsGear && (level is not null || rarity is not null || upgrades > 0 || gemSlot)
                ? new Gear(level, rarity) { Unlocked = upgrades > 0 ? upgrades : null, GemSlot = gemSlot }
                : null;
            var r = await Items.Give(player, item, count, gear, GiveOptions.Notify, skillPoints ? null : slot);
            var on = !Game.IsTickThread || Creative.IsOn(player);
            if (skillPoints)
            {
                RulesRuntime.Log(LogLevel.Info, $"creative: {name} took {r.Done}/{r.Requested} skill point(s) ({info.Name}, {item}): {r.Status}");
                return GiveReply(r, "", on);
            }
            var what = $"{r.Done} x {info.Label}" + (gear is { } g ? $" (level {g.Level?.ToString() ?? "rolled"}, {g.Rarity?.ToString() ?? "default rarity"}" +
                                                                     (upgrades > 0 ? (upgrades >= 5 ? ", all upgrades" : $", {upgrades} upgrade(s)") : "") +
                                                                     (gemSlot ? ", gem slot" : "") + ")" : "");
            RulesRuntime.Log(LogLevel.Info, $"creative: {name} took {what} ({info.Name}, {item}): {r.Status}");
            return GiveReply(r, what, on);
        }
        finally { Gives.Complete(player, ticket); }
    }

    // What refuses a give before the game is asked for the item (null: nothing, and info is the item). Give answers it;
    // /creative give fails with it before it says anything (kiln#449).
    internal static string? GiveRefusal(EntityId player, ItemId item, int count, int? level, ItemRarity? rarity, int upgrades,
        bool gemSlot, out ItemInfo? info)
    {
        info = null;
        if (!Creative.IsOn(player)) return "Taking items needs creative mode (/creative).";
        if (!GiveReady()) return "This server's game build cannot give items (kiln.items).";
        info = GiveItem(item);
        if (info is null) return $"No item {item} in this world's catalogue.";
        return ValidateGive(info, count, level, rarity) ?? ValidateExtras(info, upgrades, gemSlot, Items.GearOptionsAvailable);
    }

    // GiveRefusal's two lookups (tests replace them)
    internal static Func<bool> GiveReady = ItemsReady;
    internal static Func<ItemId, ItemInfo?> GiveItem = static id => Items.Get(id);

    internal static CreativeResult GiveReply(ItemsResult result, string what) => GiveReply(result, what, on: true);

    internal static CreativeResult GiveReply(ItemsResult result, string what, bool on)
    {
        if (result.Item.Value == SkillPointItemId)
        {
            var pts = result.Done == 1 ? "1 skill point" : $"{result.Done} skill points";
            return result.Status switch
            {
                ItemsStatus.Done => new(true, on, result.Message.Length > 0 ? $"Received {pts}. {result.Message}" : $"Received {pts}."),
                ItemsStatus.Partial => new(true, on,
                    result.Message.Length > 0 ? $"Received {result.Done} of {result.Requested} skill points. {result.Message}"
                                              : $"Received {result.Done} of {result.Requested} skill points."),
                _ => new(false, on, result.Message.Length > 0 ? result.Message : "Could not give skill points."),
            };
        }
        return result.Status switch
        {
            ItemsStatus.Done => new(true, on, $"Received {what}."),
            ItemsStatus.Partial => new(true, on, $"Received {what}. The rest did not fit."),
            ItemsStatus.NoRoom => new(false, on, "No room in your inventory."),
            _ => new(false, on, $"The game refused it: {result.Message}"),
        };
    }

    private static readonly CreativeGiveGate Gives = new();

    /// <summary>The player's backpack: every slot of their generic inventories, empty ones too, in order.</summary>
    internal static IReadOnlyList<CreativeSlot> BackpackSlots(EntityId player)
    {
        return ItemsReady() ? BackpackSlots(Items.Read(player)) : [];
    }

    internal static IReadOnlyList<CreativeSlot> BackpackSlots(InventoryContents? inv)
    {
        if (inv is not { Initialized: true, IsPlayer: true }) return [];
        var held = inv.Slots.Where(s => s.Category == InventoryCategory.Generic).ToDictionary(s => s.Slot.Value);
        var list = new List<CreativeSlot>();
        var limit = Math.Clamp(inv.GenericSlots, 0, CreativeBackpackMsg.MaxSlots);
        foreach (var (e, cat) in inv.Inventories)
        {
            if (cat != InventoryCategory.Generic) continue;
            for (var i = 0; i < 8 && list.Count < limit; i++)
            {
                var id = SlotId.Of(e, i).Value;
                list.Add(held.TryGetValue(id, out var s) ? new CreativeSlot(id, s.Item.Value, s.Count) : new CreativeSlot(id, 0, 0));
            }
        }
        return list;
    }

    internal static string? ValidateSlot(IReadOnlyList<CreativeSlot> backpack, SlotId slot, ItemInfo item)
    {
        var index = -1;
        for (var i = 0; i < backpack.Count; i++) if (backpack[i].Slot == slot.Value) { index = i; break; }
        if (index < 0) return "That slot is not in your backpack.";
        var target = backpack[index];
        if (target.Item == 0 && target.Count == 0) return null;
        if (target.Item != item.Id.Value || item.IsGear || target.Count < 1 || target.Count >= Math.Max(1, item.MaxStack))
            return "That slot must be empty or hold a matching stack with room.";
        return null;
    }

    internal static string? ValidateGive(ItemInfo info, int count, int? level, ItemRarity? rarity)
    {
        if (!CreativeCatalog.Listed(info.Id, info.Name, info.Flags)) return "This item is excluded from the creative catalogue.";
        var max = info.IsGear ? 1 : Math.Min(MaxGive, Math.Max(1, info.MaxStack));
        if (count < 1 || count > max) return $"Take between 1 and {max} items (at most one stack).";
        if (!info.IsGear && (level is not null || rarity is not null)) return "Only gear has a level or rarity.";
        int lo = Math.Max(info.LevelMin, 1), hi = Math.Min(Math.Max(info.LevelMax, lo), 255);
        if (info.IsGear && lo > hi) return "This gear has no supported level range.";
        if (level is { } l && (l < lo || l > hi)) return $"Level must be {lo}..{hi}.";
        if (rarity is { } r && !Enum.IsDefined(r)) return "Unknown rarity.";
        return null;
    }

    internal static string? ValidateExtras(ItemInfo info, int upgrades, bool gemSlot, bool available)
    {
        if (upgrades < 0 || upgrades > 5) return "Upgrades must be 0..5 (5: all).";
        if ((upgrades > 0 || gemSlot) && !info.IsGear) return "Only gear has upgrades or a gem slot.";
        if (gemSlot && info.Category != ItemCategory.Weapons) return "Only weapons have a gem slot.";
        if ((upgrades > 0 || gemSlot) && !available) return "This server's game build cannot unlock upgrades or add gem slots.";
        return null;
    }

    /// <summary>Journey mode's base level, reserving room under the character's level for the requested upgrades.
    /// Refuses an unknown character level or gear whose minimum cannot fit.</summary>
    internal static int? JourneyLevel(int? asked, int characterLevel, int lo, int hi, int upgrades = 0, ItemRarity? rarity = null)
    {
        if (characterLevel <= 0) throw new InvalidOperationException("The character's level is unavailable for Journey mode.");
        var added = Math.Min(upgrades, rarity is { } r ? (int)r + 1 : 5);
        var cap = Math.Min(characterLevel - added, hi);
        if (lo > cap) throw new InvalidOperationException("This gear's minimum level and upgrades exceed the character's level.");
        return asked is { } a ? Math.Min(a, cap) : cap;
    }

    internal static void WorldClosed() { Gives.Clear(); _cycleSpeed = null; }

    private static double? _cycleSpeed;

    /// <summary>Jumps the world's clock forward to <paramref name="hours"/> (0..24). Refused unless
    /// <see cref="MayChangeTime"/>.</summary>
    /// <seealso cref="Time.OfDay"/>
    [TickThreadOnly]
    public static CreativeResult SetTime(EntityId player, double hours)
    {
        Game.AssertTickThread();
        if (!HasPermission(player)) return new(false, Creative.IsOn(player), "Only an admin may change the time of day.");
        return SetTime(hours, NameOf(player)) with { On = Creative.IsOn(player) };
    }

    /// <summary>Jumps the world's clock forward to <paramref name="hours"/>, with no check of who asks: for the console,
    /// commands that check their own permission, and remote tools. <paramref name="who"/> goes into the log.</summary>
    [TickThreadOnly]
    public static CreativeResult SetTime(double hours, string who)
    {
        Game.AssertTickThread();
        if (!double.IsFinite(hours)) return new(false, false, "not a time of day");
        if (!TimeReady()) return new(false, false, "This build cannot set the time of day (kiln.time).");
        Time.Set(hours);
        RulesRuntime.Log(LogLevel.Info, $"creative: {who} moved the time of day to {Time.Format(hours)}");
        return new(true, false, $"The time of day is {Time.Format(hours)}.");
    }

    /// <summary>Sets the day and night cycle (Normal, Stopped, Fast) for the whole world, for this session. Refused unless
    /// <see cref="MayChangeTime"/>.</summary>
    /// <seealso cref="Time.Cycle"/>
    [TickThreadOnly]
    public static CreativeResult SetCycle(EntityId player, TimeCycle cycle)
    {
        Game.AssertTickThread();
        if (!HasPermission(player)) return new(false, Creative.IsOn(player), "Only an admin may change the day and night cycle.");
        return SetCycle(cycle, NameOf(player)) with { On = Creative.IsOn(player) };
    }

    /// <summary>Sets the day and night cycle, with no check of who asks (see <see cref="SetTime(double, string)"/>).</summary>
    [TickThreadOnly]
    public static CreativeResult SetCycle(TimeCycle cycle, string who)
    {
        Game.AssertTickThread();
        if (!Enum.IsDefined(cycle)) return new(false, false, "unknown cycle");
        if (!CycleReady()) return new(false, false, "This build cannot hold the clock's speed (kiln.time, feature time.scale).");
        // "normal" is the admin's "give the clock back": every mod's hold ends, as before 1.0 (a mod's own release ends its own)
        if (cycle == TimeCycle.Normal) Time.ReleaseAllSpeed();
        else Time.SetCycle(cycle);
        _cycleSpeed = Time.HeldSpeed;
        RulesRuntime.Log(LogLevel.Info, $"creative: {who} set the day and night cycle to {cycle}" +
                                        (Time.HeldSpeed is { } s ? $" (clock speed {s:0.##})" : ""));
        return new(true, false, cycle switch
        {
            TimeCycle.Stopped => "The sun stands still until the cycle is set going again (or the server restarts).",
            TimeCycle.Fast => $"Fast: a whole day and night in about {Time.FastCycle.TotalSeconds:0} seconds.",
            _ => "Day and night pass as the game runs them.",
        });
    }

    /// <summary>The server's catalogue for the menu: every item of this world (mods' items included), without the
    /// game's debug, test and retired entries, sorted by category and name.</summary>
    public static IReadOnlyList<ItemInfo> Catalog()
    {
        if (!ItemsReady()) return Array.Empty<ItemInfo>();
        var all = Items.All;
        if (!ReferenceEquals(all, _catalogFrom))
        {
            _catalog = all.Where(i => CreativeCatalog.Listed(i.Id, i.Name, i.Flags)).OrderBy(i => i.Category).ThenBy(i => i.Label, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _catalogFrom = all;
        }
        return _catalog;
    }

    /// <summary>The catalogue items <paramref name="player"/> has found: the game's item knowledge (keyed by the item
    /// id; set when the player picks the item up, crafts, uses or inspects it) is not empty. Null when this server
    /// cannot read knowledge (kiln.knowledge) or the player is not in game. The creative menu's journey mode lists only
    /// these.</summary>
    [TickThreadOnly]
    public static IReadOnlyList<ItemId>? Found(EntityId player)
    {
        Game.AssertTickThread();
        try
        {
            return FoundIn(player, Catalog());
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or NotSupportedException or InvalidOperationException or KeyNotFoundException)
        {
            RulesRuntime.Log(LogLevel.Info, $"creative: the items {NameOf(player)} has found are not known here: {e.Message}");
            return null;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static IReadOnlyList<ItemId>? FoundIn(EntityId player, IReadOnlyList<ItemInfo> catalog)
    {
        if (player.IsNone || Kiln.Players.Find(player) is null || !Knowledge.Available) return null;
        // Read the map once, rather than crossing the native boundary for every catalogue entry.
        var found = Knowledge.List(player).Where(k => k.Value != 0).Select(k => k.Id).ToHashSet();
        return catalog.Where(i => found.Contains(i.Id.Value)).Select(i => i.Id).ToArray();
    }

    private static IReadOnlyList<ItemInfo> _catalog = Array.Empty<ItemInfo>();
    private static IReadOnlyList<ItemInfo>? _catalogFrom;

    internal static bool HasPermission(EntityId player)
    {
        if (player.IsNone) return false;
        try
        {
            if (CreativeNet.Hosting(out var self) && self == player) return true;  // a hosted world's host has every right
            return Permissions.Has(player, Creative.PermissionNode);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool ItemsReady()
    {
        try
        {
            return Items.Available && Items.CanTransact;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool TimeReady()
    {
        try
        {
            return Time.Available && Time.Ready;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool CycleReady()
    {
        try
        {
            return TimeReady() && Time.CanSetSpeed;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static string NameOf(EntityId e)
    {
        try
        {
            return Kiln.Players.Find(e)?.Name is { Length: > 0 } n ? n : $"player {e}";
        }
        catch (Exception)
        {
            return $"player {e}";
        }
    }
}

/// <summary>The creative menu's server half: answers <see cref="CreativeNet"/> requests.</summary>
internal static class CreativeServer
{
    private const int PageSize = 150;

    /// <summary>Runs one request of the menu (tick thread). <paramref name="queuedMs"/>: how long it waited in the inbox
    /// (kiln.log's line for every request that gets an answer says it; -1: not from the inbox).</summary>
    public static void Handle(EntityId player, CreativeRequest req, bool local, long queuedMs = -1)
    {
        Game.AssertTickThread();
        if (player.IsNone) return;
        switch (req.Kind)
        {
            case CreativeAsk.State:
                CreativeNet.SendState(player, StateOf(player), local);
                return;
            case CreativeAsk.Give:
                _ = GiveAsync(player, req, local, queuedMs);
                return;
            case CreativeAsk.Time:
                Answer(player, req, CreativeTools.SetTime(player, req.Value), local, queuedMs);
                return;
            case CreativeAsk.Cycle:
                Answer(player, req, Enum.IsDefined((TimeCycle)req.Count) ? CreativeTools.SetCycle(player, (TimeCycle)req.Count)
                    : new CreativeResult(false, Creative.IsOn(player), "unknown cycle"), local, queuedMs);
                return;
            case CreativeAsk.Creative:
                // only the permission's holders: Creative.Set itself does not check who asks
                Answer(player, req, MenuResult(CreativeAsk.Creative, req.Count != 0, CreativeTools.HasPermission(player) ? Creative.Set(player, req.Count != 0)
                    : new CreativeResult(false, Creative.IsOn(player), "You may not use /creative.")), local, queuedMs);
                return;
            case CreativeAsk.Catalog:
                SendPage(player, req.Count, local);
                return;
            case CreativeAsk.Backpack:
                CreativeNet.SendBackpack(player, new CreativeBackpackMsg(Creative.IsOn(player) ? CreativeTools.BackpackSlots(player) : []), local);
                return;
            case CreativeAsk.Effect:
                Answer(player, req, CreativeNet.ValidEffectRequest(req)
                    ? Creative.SetEffect(player, CreativeEffects.Find(req.Item)!.Name, req.Count == 1)
                    : new CreativeResult(false, Creative.IsOn(player), "Invalid Creative effect request."), local, queuedMs);
                return;
            case CreativeAsk.Flight:
                Answer(player, req, Enum.IsDefined((CharacterFlightMode)req.Count) ? Creative.SetFlight(player, (CharacterFlightMode)req.Count)
                    : new CreativeResult(false, Creative.IsOn(player), "unknown flight mode"), local, queuedMs);
                return;
            case CreativeAsk.Boost:
                var boost = CreativeNet.ValidBoostRequest(req) ? Creative.SetBoostStrength(player, req.Value)
                    : new CreativeResult(false, Creative.IsOn(player), "Invalid glider boost strength request.");
                if (req.Count == 1) Answer(player, req, boost, local, queuedMs);
                else CreativeNet.SendState(player, StateOf(player), local);  // a resync: the state only
                return;
            case CreativeAsk.Map:
                // the player's own game's setting, for /creative status: no answer (the game asks nothing)
                if (CreativeNet.ValidMapReport(req)) Creative.NoteMap(player, (int)req.Item, MapAllowed(player) ? req.Count : 0);
                return;
            case CreativeAsk.Found:
                var found = CreativeTools.Found(player);
                CreativeNet.SendFound(player, new CreativeFoundMsg(found is not null, found?.Select(i => i.Value).ToArray() ?? []), local);
                return;
        }
    }

    private static async Task GiveAsync(EntityId player, CreativeRequest req, bool local, long queuedMs)
    {
        var session = CreativeNet.Session;
        CreativeResult r;
        try
        {
            if (req.Level < -1 || req.Rarity < -1 || req.Rarity > (int)ItemRarity.Legendary || !CreativeGiveOptions.Valid(req.Options))
            {
                var invalid = new CreativeResult(false, Creative.IsOn(player), "Invalid level, rarity or gear options.");
                CreativeNet.SendReply(player, new CreativeReplyMsg(invalid.Ok, invalid.Message), local);
                Handled(player, req, invalid, queuedMs);
                return;
            }
            int? level = req.Level >= 0 ? req.Level : null;
            var journey = (req.Options & CreativeGiveOptions.Journey) != 0;
            if (journey && Items.Get(new ItemId(req.Item)) is { IsGear: true } gearInfo)
            {
                var lv = Progression.Available ? Progression.Get(player)?.Level ?? 0 : 0;
                int lo = Math.Max(gearInfo.LevelMin, 1), hi = Math.Min(Math.Max(gearInfo.LevelMax, lo), 255);
                level = CreativeTools.JourneyLevel(level, lv, lo, hi, req.Options & CreativeGiveOptions.UpgradesMask,
                    req.Rarity >= 0 ? (ItemRarity)req.Rarity : null);
            }
            r = await CreativeTools.Give(player, new ItemId(req.Item), req.Count, level,
                req.Rarity is >= 0 and <= (int)ItemRarity.Legendary ? (ItemRarity)req.Rarity : null,
                req.Options & CreativeGiveOptions.UpgradesMask, (req.Options & CreativeGiveOptions.GemSlot) != 0,
                req.Slot != 0 ? new SlotId(req.Slot) : null);
        }
        catch (Exception e)
        {
            r = new CreativeResult(false, false, e.Message);
        }
        CreativeNet.Post(() =>
        {
            CreativeNet.SendReply(player, new CreativeReplyMsg(r.Ok, r.Message), local);
            if (req.Slot != 0) CreativeNet.SendBackpack(player, new CreativeBackpackMsg(CreativeTools.BackpackSlots(player)), local);
            Handled(player, req, r, queuedMs);
        }, session);
    }

    /// <summary>What the menu is told about a request it made: the command's long answer stays in chat.</summary>
    internal static CreativeResult MenuResult(CreativeAsk kind, bool on, CreativeResult r) =>
        kind == CreativeAsk.Creative && r.Ok ? r with { Message = on ? "Creative mode is on." : "Creative mode is off." } : r;

    private static void Answer(EntityId player, CreativeRequest req, CreativeResult r, bool local, long queuedMs)
    {
        CreativeNet.SendReply(player, new CreativeReplyMsg(r.Ok, r.Message), local);
        CreativeNet.SendState(player, StateOf(player), local);
        Handled(player, req, r, queuedMs);
    }

    /// <summary>kiln.log's line for a request the menu waits an answer for: who asked what, ok or refused with the answer
    /// the menu shows, and how long it waited for the tick (a refusal was only on the menu's reply line before).</summary>
    internal static void Handled(EntityId player, CreativeRequest req, CreativeResult r, long queuedMs) =>
        CreativeNet.Note(LogLevel.Info, $"creative menu: {CreativeTools.NameOf(player)} asked {CreativeNet.Describe(req)}: " +
                                        (r.Ok ? "ok" : "refused") + (r.Message.Length > 0 ? ": " + r.Message : "") +
                                        (queuedMs >= 0 ? $" (queued {queuedMs} ms)" : ""));

    /// <summary>Tells a player's game what changed (creative mode on or off for them).</summary>
    public static void Push(EntityId player)
    {
        try
        {
            CreativeNet.SendState(player, StateOf(player), local: false);
        }
        catch (Exception)
        {
            // no channel, or the player left
        }
    }

    /// <summary>Which world and character <paramref name="player"/> plays: the world's id (Kiln.Saves) and the game's
    /// CharacterId (kiln.characters). Empty parts when not known (yet).</summary>
    public static CreativePlace PlaceOf(EntityId player)
    {
        var world = "";
        var character = Guid.Empty;
        try
        {
            world = Saves.WorldId ?? "";
        }
        catch (Exception)
        {
            // no Kiln.Saves here
        }
        try
        {
            character = Kiln.Players.Find(player)?.CharacterId ?? Guid.Empty;
        }
        catch (Exception)
        {
            // no kiln.characters here
        }
        return new CreativePlace(world, character);
    }

    internal static bool MapAllowed(EntityId player) => CreativeTools.HasPermission(player) || Creative.IsOn(player);

    public static CreativeStateMsg StateOf(EntityId player)
    {
        var a = CreativeAccess.None;
        var admin = CreativeTools.HasPermission(player);
        // since 0.2.0-dev.32.37 never Idle for Creative Mode (Flame): both run, the player picks the overlaps
        if (admin) a |= CreativeAccess.Admin;
        if (Creative.IsOn(player)) a |= CreativeAccess.On;
        if (CreativeTools.CanGive(player)) a |= CreativeAccess.Give;
        if (admin && CreativeTools.TimeReady()) a |= CreativeAccess.Time;
        if (admin && CreativeTools.CycleReady()) a |= CreativeAccess.Cycle;
        if (Creative.IsOn(player))
        {
            try
            {
                if (RulesRuntime.Limits.AllowCharacterFlight && Rules.Status() is { CharacterFlight: true } && RulesRuntime.CanPredictFlight(player))
                    a |= CreativeAccess.FlightAllowed;
                a |= RulesRuntime.Fresh(player).CharacterFlight switch
                {
                    CharacterFlightMode.Unlimited => CreativeAccess.FlightUnlimited,
                    CharacterFlightMode.BuildingArea => CreativeAccess.FlightBuildingArea,
                    _ => CreativeAccess.None,
                };
            }
            catch (Exception)
            {
                // the world is closing
            }
        }
        var hours = -1.0;
        var cycle = TimeCycle.Normal;
        if (CreativeTools.TimeReady())
        {
            try
            {
                hours = Time.OfDay;
                cycle = Time.Cycle;
            }
            catch (Exception)
            {
                // the world is closing
            }
        }
        string rules;
        try
        {
            rules = Creative.Describe(player, RulesRuntime.Fresh(player));
        }
        catch (Exception)
        {
            rules = "";
        }
        return new CreativeStateMsg(a, cycle, hours, rules, Creative.Status(), Creative.Effects(player));
    }

    private static void SendPage(EntityId player, int start, bool local)
    {
        var all = CreativeTools.Catalog();
        start = Math.Clamp(start, 0, all.Count);
        var page = new List<CreativeItem>(Math.Min(PageSize, all.Count - start));
        for (var i = start; i < all.Count && page.Count < PageSize; i++)
        {
            var x = all[i];
            page.Add(new CreativeItem(x.Id.Value, x.Name, x.Label, x.Category, x.Rarity, x.IsGear, x.LevelMin, x.LevelMax, x.MaxStack));
        }
        CreativeNet.SendCatalog(player, new CreativeCatalogMsg(start, all.Count, page), local);
    }
}

/// <summary>Which catalogue entries the creative menu lists (pure: unit-tested).</summary>
internal static class CreativeCatalog
{
    // debug names of entries a player should not take: the game's test, debug and retired items. Never asked for a mod's item.
    private static readonly string[] Hidden =
        ["debug", "_test", "test_", "deprecated", "unused", "hasbugs", "dummy", "placeholder", "_wip", "cheat", "_dev_", "template"];

    // unfinished game pieces whose names do not say so: the object they place is the game's placeholder. Fake Stair
    // Passage places template 51d3cb9d, whose model is dummy_objects_exit (a red X, material dummy_red) and whose collider
    // has no shape, so the hammer cannot hit it and it stays (report of 2026-12-08). Of all the game's items it is the only
    // one whose placed template has that model (docs/re/build.md, "Placeholder pieces").
    private static readonly HashSet<string> Unfinished = new(StringComparer.OrdinalIgnoreCase) { "Base_Stairs_Secret_Fake" };

    // prefixes and exact names of proven inert base-game non-items: character-creator colour swatches miscategorized as
    // Equipment (Icon_*), internal skill/movement action descriptors (Ability_*), quest-log reward preview icons
    // (quest_reward_icon_*), test items (TestItem_*), an internal blueprint without IsBlueprint (_no_blueprint_flag_*),
    // null-sequence unnamed stubs, inert Materials lore-UI stubs, and the internal default unarmed weapon. Checked ONLY
    // for base-game item ids (ItemCatalog.Ships), never for items added by mods.
    private static readonly string[] HiddenBaseGamePrefixes =
        ["Icon_", "Ability_", "quest_reward_icon_", "TestItem_", "_no_blueprint_flag_"];

    private static readonly HashSet<string> HiddenBaseGameNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Consumable_Orb_Health",
        "Surprise_Enemy_SkeletonSkull",
        "8kLoreText_OpenBook_Item",
        "LoreText_Guidance_BrokenVillage",
        "_Weapon_Unarmed_Fists_Hand_lvl00",
    };

    public static bool Listed(string name, uint flags)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        foreach (var h in Hidden)
            if (name.Contains(h, StringComparison.OrdinalIgnoreCase)) return false;
        return !Unfinished.Contains(name);
    }

    public static bool Listed(ItemId id, string name, uint flags)
    {
        // a mod's item is listed whatever its name says: "_test" there is an item its author wants to try
        if (id.Value != 0 && !ItemCatalog.Ships(id.Value)) return !string.IsNullOrWhiteSpace(name);
        if (!Listed(name, flags)) return false;
        if (id.Value == 0) return true;
        foreach (var p in HiddenBaseGamePrefixes)
            if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return false;
        return !HiddenBaseGameNames.Contains(name);
    }

    /// <summary>Weapons, armour, rings and gems: what "without equipment" leaves out (bombs, arrows, food, potions and
    /// tools stay).</summary>
    public static bool IsEquipment(ItemCategory category, bool isGear) =>
        category is ItemCategory.Weapons or ItemCategory.Equipment or ItemCategory.WeaponGem || (isGear && category != ItemCategory.Tools);

    /// <summary>Does <paramref name="query"/> (words, any order, any case) match the item?</summary>
    public static bool Matches(string query, string label, string name)
    {
        return MatchesWords(SearchWords(query), label, name);
    }

    internal static string[] SearchWords(string query) => query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    internal static bool FoundMatches(bool journey, IReadOnlySet<uint>? found, uint id) => !journey || found?.Contains(id) == true;

    internal static bool MatchesWords(IReadOnlyList<string> words, string label, string name)
    {
        foreach (var w in words)
            if (!label.Contains(w, StringComparison.OrdinalIgnoreCase) && !name.Contains(w, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}

// Shared by the channel, commands and admin ops. Tick-thread admission; a request occupies its slot until the
// inventory transaction completes. Old completions cannot release a new world's slot for a reused entity id.
internal sealed class CreativeGiveGate
{
    private readonly Dictionary<EntityId, (long At, long Ticket, bool Pending)> _players = new();
    private long _next;
    public bool TryEnter(EntityId player, long now, out long ticket)
    {
        lock (_players)
        {
            ticket = 0;
            if (_players.TryGetValue(player, out var last) && (last.Pending || now - last.At < 250)) return false;
            if (_players.Count >= 1024)
                foreach (var p in _players.Where(p => !p.Value.Pending && now - p.Value.At >= 250).Select(p => p.Key).ToArray())
                    _players.Remove(p);
            if (_players.Count >= 1024 && !_players.ContainsKey(player)) return false;
            ticket = ++_next;
            _players[player] = (now, ticket, true);
            return true;
        }
    }
    public void Complete(EntityId player, long ticket)
    {
        lock (_players)
            if (_players.TryGetValue(player, out var p) && p.Ticket == ticket) _players[player] = (p.At, p.Ticket, false);
    }
    public void Clear() { lock (_players) _players.Clear(); }
}
