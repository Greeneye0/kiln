// SPDX-License-Identifier: MIT
// Bots that fight as a player does. The script says what; the bot turns its camera to the target and presses the button,
// and everything after that is the game's: which blow the weapon gives, when it lands, whom it reaches, what it costs.
//   arm {id, item, count?, slot?}   gives the item (a weapon it has already is not given again) and puts it where the game
//                                has it: a weapon or tool on the action bar and in hand, a shield, arrows, a spell or
//                                armour in their slots; slot: "RangedWeapon" for a bow or staff there. {slot, item, class}
//   swing {id, target | at, times?, kind?, weapon?}   `times` (1) blows, one after the other, at an entity or a place.
//                                kind: "light" (the button tapped, the default), "heavy" (held) or "special" (the
//                                weapon's skill). A bow or staff aims, draws and shoots instead. The answer comes at
//                                once: {started, weapon, last}; each blow ends with the event `swing.done`, whose `presses`
//                                says how often the button was pressed before the game began it (3 at most)
//   block {id, on, target?}      the guard is up (towards the target, kept there) or down, once the game says so
// Every hit on a creature or player is the event `hit.done`, or `block.done` when a bot's guard took it, counted from the
// game's own HitEvent. docs/re/labbot.md, "Blows and guards", says how the game takes a button to a blow.
using System.Numerics;
using System.Text.Json.Nodes;
using Kiln;

namespace LabBotTest;

public sealed partial class LabBotTestMod
{
    private const double Click = 0.1;         // a tapped button, in seconds
    private const double ToStart = 2;         // from the button to the blow's first step
    private const double ToEnd = 10;          // the longest blow
    private const double ToDraw = 8;          // aiming and drawing the slowest bow
    private const int Presses = 3;            // the first tap after a new character's first scene begins nothing: a player clicks again

    // the actions of a player that are blows, by what started them
    private static readonly PlayerStateId[] BlowTriggers =
    [
        PlayerStateId.ActionPrimary, PlayerStateId.ActionPrimary_Tap, PlayerStateId.ActionPrimary_Hold, PlayerStateId.ActionHeavy,
        PlayerStateId.ActionSecondary, PlayerStateId.ActionTool, PlayerStateId.ActionSpecialAbility, PlayerStateId.ActionExternalAbortAndOverride,
    ];

    private sealed class Fighter(LabBotInfo bot, Buttons buttons)
    {
        public readonly LabBotInfo Bot = bot;
        public readonly Buttons Buttons = buttons;
        public readonly List<Hit> Landed = [];     // since its last blow began
        public Func<WorldPosition?>? Target;       // what its camera is kept on
        public bool Swinging, Shot, Written;
    }

    private readonly Dictionary<int, Fighter> _fighters = [];
    private (int At, Func<string, int?> BitOf)? _bits;
    private (int Version, int Index, int Bars)? _choice;  // PlayerInput's action bar choice, SlotSelection's bars
    private (GameType Type, HitLayout Layout)? _hit;
    private (int Kind, int Draw)? _ranged;    // NetworkRangedWeapon: bow (0) or staff, and how long its draw takes

    // ---- what this game build calls things ----

    private (int, Func<string, int?>)? LoadBits()
    {
        var input = GameTypes.Find("PlayerInput");
        var client = input?.Field("fromClient");
        var word = client?.Type.Resolved.Field("digitalInput");
        var bits = GameTypes.Find("PlayerInputType")?.EnumValues.ToDictionary(v => v.Name, v => (int)v.Value);
        if (client is { } c && word is { } w && bits is not null) return (c.Offset + w.Offset, name => bits.TryGetValue(name, out var bit) ? bit : null);
        Fault("lab-agent", "this game build has no PlayerInput.fromClient.digitalInput or no PlayerInputType: bots cannot swing or block");
        return null;
    }

    private (int, int, int)? LoadChoice()
    {
        var client = GameTypes.Find("PlayerInput")?.Field("fromClient");
        var choice = client?.Type.Resolved.Field("actionbarSelectionAction");
        var version = choice?.Type.Resolved.Field("versionData");
        var index = choice?.Type.Resolved.Field("selectedIndex");
        var bars = GameTypes.Find("SlotSelection")?.Field("actionbarEntityIds");
        if (client is { } c && choice is { } a && version is { } v && index is { } i && bars is { } b)
            return (c.Offset + a.Offset + v.Offset, c.Offset + a.Offset + i.Offset, b.Offset);
        Fault("lab-agent", "this game build has no PlayerInput.fromClient.actionbarSelectionAction or no SlotSelection.actionbarEntityIds: bots cannot take a weapon in hand");
        return null;
    }

    private (int, int)? LoadRanged()
    {
        var weapon = GameTypes.Find("NetworkRangedWeapon")?.Field("weaponParameters");
        var kind = weapon?.Type.Resolved.Field("weaponType");
        var draw = weapon?.Type.Resolved.Field("chargeDuration");
        if (weapon is { } w && kind is { } k && draw is { } d) return (w.Offset + k.Offset, w.Offset + d.Offset);
        Fault("lab-agent", "this game build has no NetworkRangedWeapon.weaponParameters with weaponType and chargeDuration: bots cannot shoot a bow");
        return null;
    }

    private (GameType, HitLayout)? LoadHits()
    {
        var type = GameTypes.Find("HitEvent");
        var flags = GameTypes.Find("HitEventFlags")?.EnumValues.ToDictionary(v => v.Name, v => (int)v.Value) ?? [];
        try
        {
            if (type is null) throw new InvalidOperationException("this game build has no HitEvent: hits cannot be counted");
            return (type, HitLayout.Of(name => type.Field(name)?.Offset, name => flags.TryGetValue(name, out var bit) ? bit : null));
        }
        catch (InvalidOperationException e)
        {
            Fault("lab-agent", e.Message);
            return null;
        }
    }

    // ---- every step ----

    // before the step: the camera on the target, and the buttons' bits where a player's own input message would have put
    // them (players/InputApply copies it there in the step; for a bot no message comes, so what is written here stays)
    private void PressButtons(double seconds)
    {
        if (_bits is not { } word) return;
        foreach (var f in _fighters.Values.ToArray())
        {
            if (!BotPeers.Still(f.Bot, LabBots.Info(f.Bot.Id)))
            {
                _fighters.Remove(f.Bot.Id);
                continue;
            }
            if (f.Target?.Invoke() is { } at) LookAt(f.Bot, at);
            var bits = f.Buttons.Next(seconds);
            if (bits == 0 && !f.Written) continue;
            if (World.ReadBytes(f.Bot.Entity, "PlayerInput") is not { } input) continue;
            var held = BitConverter.ToUInt64(input, word.At);
            World.WriteRaw(f.Bot.Entity, "PlayerInput", word.At, (held & ~f.Buttons.All) | bits);
            f.Written = bits != 0;
        }
    }

    // after the step: the hits the game applied in it
    private void CountHits()
    {
        if (_hit is not { } hit) return;
        var step = new List<Hit>();
        GameEvents.Each(hit.Type, e =>
        {
            if (Hit.Read(e.Bytes, hit.Layout) is { } h) step.Add(h);
        });
        foreach (var h in Hit.PerBlow(step))
        {
            if (h.Blocked && BotOf(h.Target) is { } guard)
                Raise("block.done", new() { ["bot"] = guard, ["by"] = h.By, ["damage"] = h.Damage, ["stamina"] = h.Stamina });
            if (h.Damage <= 0) continue;
            var health = Combat.TryGetHealth(new EntityId(h.Target), out var now) ? now.Current : (int?)null;
            Raise("hit.done", new() { ["by"] = h.By, ["target"] = h.Target, ["damage"] = h.Damage, ["health"] = health, ["impact"] = h.Impact });
            foreach (var f in _fighters.Values)
                if (f.Bot.Entity.Value == h.By) f.Landed.Add(h);
            if (h.Killing && BotOf(h.Target) is { } dead) Raise("bot.died", new() { ["bot"] = dead, ["by"] = h.By });
        }
        foreach (var f in _fighters.Values)
            if (f.Swinging && PlayerStates.Is(f.Bot.Entity, PlayerStateId.InRangeCombatShooting)) f.Shot = true;
    }

    // ---- the ops ----

    private Fighter FighterOf(LabBotInfo b)
    {
        if (_fighters.TryGetValue(b.Id, out var known) && BotPeers.Still(known.Bot, b)) return known;
        if (_bits is not { } word) throw new InvalidOperationException("bots cannot swing or block on this game build (the fault event says why)");
        return _fighters[b.Id] = new Fighter(b, new Buttons(word.BitOf));
    }

    private static string ClassOf(ItemInfo item) =>
        GameTypes.Find("EquipmentSlotType")?.EnumValues.FirstOrDefault(v => v.Value == item.EquipSlot).Name ?? $"class {item.EquipSlot}";

    private static ItemInfo? InfoOf(ItemId item) => item.IsNone ? null : Items.Lookup(item.Value.ToString());

    // where the game has an item of a class; null: on the action bar, in hand when chosen there
    private static EquipmentSlot? SlotOf(ItemInfo item) => ClassOf(item) switch
    {
        "MeleeWeapon" or "Tool" or "BuildTool" or "MidRangeWeapon" or "RangeWeapon" => null,  // BuildTool: also the pickaxes
        "Shield" => EquipmentSlot.Shield,
        "Arrow" => EquipmentSlot.Arrow,
        "Spell" => EquipmentSlot.Spell,
        "Armour_Head" => EquipmentSlot.ArmourHead,
        "Armour_UpperBody" => EquipmentSlot.ArmourUpperBody,
        "Armour_Arms" => EquipmentSlot.ArmourArms,
        "Armour_LowerBody" => EquipmentSlot.ArmourLowerBody,
        "Armour_Feet" => EquipmentSlot.ArmourFeet,
        "Armour_Ring" => EquipmentSlot.Ring0,
        "Glider" => EquipmentSlot.Glider,
        "HookShot" => EquipmentSlot.HookShot,
        var other => throw new ArgumentException($"arm: {item.Name} is of the class {other}: no weapon, tool, shield, ammunition or armour"),
    };

    private JsonObject Arm(JsonObject rq, NetPeer sender, long seq)
    {
        var b = InGame(rq);
        if (_fighters.TryGetValue(b.Id, out var f) && f.Swinging) return Error($"arm: bot {b.Id} '{b.Name}' is still swinging: wait for its last swing.done");
        Later(sender, seq, async () =>
        {
            var item = await ItemOf(rq);
            await SceneOver(b, "arm");
            var slot = (string?)rq["slot"] switch
            {
                null => SlotOf(item),
                "RangedWeapon" => EquipmentSlot.RangedWeapon,
                var other => throw new ArgumentException($"arm: slot '{other}' is RangedWeapon, or left out"),
            };
            var count = rq["count"]?.GetValue<int>() ?? (slot is EquipmentSlot.Arrow or EquipmentSlot.Spell ? Math.Max(1, Math.Min(50, item.MaxStack)) : 1);
            if (slot is { } worn)
            {
                var r = await Items.GiveEquip(b.Entity, item.Id, count, worn);
                return r.Ok ? Armed(worn.ToString()) : Error($"arm: {item.Name} does not go into the slot {worn}: {r.Reason}");
            }
            var why = await TakeInHand(b, item, count);
            return why.Length == 0 ? Armed("hand") : Error($"arm: {why}");

            JsonObject Armed(string where) => new() { ["id"] = b.Id, ["slot"] = where, ["item"] = item.Name, ["class"] = ClassOf(item), ["last"] = _events.Last };
        });
        return new JsonObject { ["pending"] = true };
    }

    // The game has a weapon in hand when its slot of the action bar is chosen. A player's choice is a slot number and a raised
    // version in the input message; no message comes for a bot, so both are written where it would have put them.
    private async Task<string> TakeInHand(LabBotInfo b, ItemInfo item, int count)
    {
        if (_choice is not { } choice) return "bots cannot take a weapon in hand on this game build (the fault event says why)";
        var selection = World.ReadBytes(b.Entity, "SlotSelection") ?? throw new InvalidOperationException("arm: the bot has no SlotSelection");
        uint[] bars = [BitConverter.ToUInt32(selection, choice.Bars), BitConverter.ToUInt32(selection, choice.Bars + 4)];
        var held = Items.Read(b.Entity)?.Slots.Where(x => x.Count > 0).ToDictionary(x => x.Slot, x => x.Item.Value) ?? [];
        if (ActionBar.PlaceFor(item.Id.Value, bars, (bar, index) => held.GetValueOrDefault(SlotId.Of(new EntityId(bar), index))) is not (var number, var hasIt))
            return $"the bot's action bar is full and {item.Name} finds no place (give it to another bot)";
        if (!hasIt)
        {
            var slot = SlotId.Of(new EntityId(bars[number / ActionBar.PerBar]), number % ActionBar.PerBar);
            var given = await Items.Give(b.Entity, item.Id, count, slot: slot);
            if (!given.Succeeded) return $"{item.Name} is not given: {given.Status} {given.Message}";
            StillThere(b, "arm");
        }
        var input = World.ReadBytes(b.Entity, "PlayerInput") ?? throw new InvalidOperationException("arm: the bot has no PlayerInput");
        World.WriteRaw(b.Entity, "PlayerInput", choice.Index, (byte)number);
        World.WriteRaw(b.Entity, "PlayerInput", choice.Version, BitConverter.ToUInt32(input, choice.Version) + 1);
        return await Until(b, "arm", 3, () => Items.Held(b.Entity).Item == item.Id) ? ""
            : $"{item.Name} lies on the action bar (slot {number}) and is chosen, but the bot holds {InfoOf(Items.Held(b.Entity).Item)?.Name ?? "nothing"} " +
              $"(chosen: {PlayerStates.EquipmentOf(b.Entity)?.HotbarIndex}; states: {TryStates(b.Entity)})";
    }

    private JsonObject Swing(JsonObject rq)
    {
        var b = InGame(rq);
        var f = FighterOf(b);
        if (f.Swinging) return Error($"swing: bot {b.Id} '{b.Name}' is still swinging: wait for its last swing.done");
        var times = rq["times"]?.GetValue<int>() ?? 1;
        if (times is < 1 or > 200) throw new ArgumentException($"swing: times {times} is not 1 to 200");
        var kind = (string?)rq["kind"] ?? "light";
        if (kind is not ("light" or "heavy" or "special")) throw new ArgumentException($"swing: kind '{kind}' is light, heavy or special");
        var target = TargetOf(rq) ?? throw new ArgumentException("swing: neither target (an entity) nor at ([x, y, z])");
        if (target() is null) return Error($"swing: the target {rq["target"]} is not in the world");
        // the ranged slot's bow is drawn whatever the bot holds
        var fromSlot = (string?)rq["weapon"] == "RangedWeapon";
        var item = InfoOf((fromSlot ? Items.Equipped(b.Entity, EquipmentSlot.RangedWeapon) : Items.Held(b.Entity)).Item);
        if (fromSlot && item is null) return Error("swing: the bot has nothing in its ranged slot (arm it with a bow or staff)");
        var weapon = item?.Name ?? "bare hands";
        var draws = fromSlot || item is not null && ClassOf(item) == "RangeWeapon";
        f.Swinging = true;
        f.Target = target;
        var last = _events.Last;
        _ = All();
        return new JsonObject { ["id"] = b.Id, ["started"] = times, ["weapon"] = weapon, ["last"] = last };

        async Task All()
        {
            var broken = "";
            for (var i = 1; i <= times; i++)
            {
                var done = new JsonObject { ["bot"] = b.Id, ["weapon"] = weapon, ["blow"] = i };
                try
                {
                    if (broken.Length == 0) broken = draws ? await Shoot(f, fromSlot ? Button.AimRangedSlot : Button.Guard, done) : await Strike(f, kind, done);
                }
                catch (Exception e)
                {
                    broken = e.Message;
                }
                done["started"] = broken.Length == 0;
                if (broken.Length > 0) done["error"] = broken;
                done["hits"] = f.Landed.Count;
                if (target() is { } at && World.TryGetPosition(b.Entity, out var from)) done["distance"] = Math.Round(from.DistanceTo(at), 2);
                Raise("swing.done", done);
                f.Landed.Clear();
            }
            f.Buttons.ReleaseAll();
            f.Swinging = false;
            f.Target = null;
        }
    }

    private JsonObject Block(JsonObject rq, NetPeer sender, long seq)
    {
        var b = InGame(rq);
        var f = FighterOf(b);
        var on = rq["on"]?.GetValue<bool>() ?? throw new ArgumentException("block: no on (true or false)");
        if (f.Swinging) return Error($"block: bot {b.Id} '{b.Name}' is still swinging: wait for its last swing.done");
        Later(sender, seq, async () =>
        {
            await SceneOver(b, "block");
            f.Target = on ? TargetOf(rq) : null;
            if (on) f.Buttons.Press(Button.Guard);
            else f.Buttons.Release(Button.Guard);
            if (await Until(b, "block", 3, () => PlayerStates.Is(b.Entity, PlayerStateId.Blocking) == on))
                return new JsonObject { ["id"] = b.Id, ["on"] = on, ["last"] = _events.Last };
            f.Buttons.Release(Button.Guard);
            f.Target = null;
            return Error($"block: the guard of bot {b.Id} '{b.Name}' is still {(on ? "down" : "up")} after 3 s " +
                         $"(shield: {InfoOf(Items.Equipped(b.Entity, EquipmentSlot.Shield).Item)?.Name ?? "none"}; states: {TryStates(b.Entity)})");
        });
        return new JsonObject { ["pending"] = true };
    }

    // ---- one blow; the answer is why there was none, "" when there was one ----

    private async Task<string> Strike(Fighter f, string kind, JsonObject done)
    {
        await HandsFree(f);
        var button = kind == "special" ? Button.Special : Button.Attack;
        var before = PlayerStates.Read(f.Bot.Entity)?.Action;
        f.Landed.Clear();
        PlayerAction? blow = null;
        bool Begun() => (blow = PlayerStates.Read(f.Bot.Entity)?.Action) is { } a && IsBlow(a) && !IsSame(a, before);
        var begun = false;
        for (var press = 1; press <= Presses && !begun; press++)
        {
            done["presses"] = press;
            f.Buttons.Press(button);
            if (kind == "heavy") await Until(f.Bot, "swing", ToStart, Begun);
            else await Until(f.Bot, "swing", ToStart, () => f.Buttons.HeldFor(button) >= Click);
            f.Buttons.Release(button);
            begun = await Until(f.Bot, "swing", ToStart, Begun);
        }
        if (!begun) return $"the button was pressed {Presses} times and the game began no blow within {ToStart} s of any (states: {TryStates(f.Bot.Entity)})";
        done["sequence"] = blow!.SequenceName;
        done["trigger"] = blow.Trigger.ToString();
        if (!await Until(f.Bot, "swing", ToEnd, () => Ended(PlayerStates.Read(f.Bot.Entity)?.Action, blow)))
            return $"the blow {blow.SequenceName} did not end within {ToEnd} s";
        await Steps(f.Bot, 3);  // a hit Kiln held for a mod lands one step after its blow
        return kind == "heavy" && blow.Trigger != PlayerStateId.ActionHeavy
            ? $"a heavy blow was asked for and the game gave {blow.SequenceName} ({blow.Trigger}): this weapon has none" : "";
    }

    private async Task<string> Shoot(Fighter f, Button aim, JsonObject done)
    {
        await HandsFree(f);
        f.Landed.Clear();
        f.Shot = false;
        f.Buttons.Press(aim);
        if (!await Until(f.Bot, "swing", ToStart, () => PlayerStates.Is(f.Bot.Entity, PlayerStateId.InRangeCombat)))
            return Lowered($"the bot does not aim within {ToStart} s");
        // a staff takes the press at once and casts when it is charged; aiming alone draws a bow, and a press before the end
        // of the draw is lost, however long the button stays down
        double aimed = _clock;
        double? since = null;
        if (!await Until(f.Bot, "swing", ToDraw, Ready)) return Lowered($"the bot aims and its bow is not drawn within {ToDraw} s (has it arrows?)");
        f.Buttons.Press(Button.Attack);
        if (!await Until(f.Bot, "swing", ToDraw, () => f.Shot))
            return Lowered($"the bot aims and no shot left within {ToDraw} s of the press (has it arrows, a spell, mana?)");
        done["sequence"] = PlayerStates.Read(f.Bot.Entity)?.Action?.SequenceName;
        f.Buttons.Release(Button.Attack);
        f.Buttons.Release(aim);
        if (!await Until(f.Bot, "swing", ToEnd, () => !PlayerStates.Is(f.Bot.Entity, PlayerStateId.InRangeCombat)))
            return $"the shot left and the bot still aims after {ToEnd} s";
        return "";

        bool Ready()
        {
            if (!PlayerStates.Is(f.Bot.Entity, PlayerStateId.InRangeCombatPreparing)) since = null;
            else since ??= _clock;
            if (BowDraw(f.Bot.Entity) is not { } draw) return _clock - aimed >= Click;
            return since is { } began && _clock - began >= draw + Click;
        }

        string Lowered(string why)
        {
            f.Buttons.ReleaseAll();
            return $"{why} (states: {TryStates(f.Bot.Entity)})";
        }
    }

    // how long the bow in use takes to its full draw, in seconds; null for a staff
    private double? BowDraw(EntityId bot) =>
        _ranged is { } at && World.ReadBytes(bot, "NetworkRangedWeapon") is { } weapon && weapon[at.Kind] == 0 ? BitConverter.ToInt64(weapon, at.Draw) / 1e9 : null;

    private static bool IsBlow(PlayerAction a) => Array.IndexOf(BlowTriggers, a.Trigger) >= 0;

    private static bool IsSame(PlayerAction a, PlayerAction? b) => b is not null && a.Sequence == b.Sequence && a.TriggerTime == b.TriggerTime;

    private static bool Ended(PlayerAction? now, PlayerAction? blow) =>
        now is null || blow is null || !IsSame(now, blow) || now.Length > TimeSpan.Zero && now.Played >= now.Length;

    private async Task HandsFree(Fighter f)
    {
        await SceneOver(f.Bot, "swing");
        PlayerAction? running = null;
        if (!await Until(f.Bot, "swing", ToEnd, () => (running = PlayerStates.Read(f.Bot.Entity)?.Action) is not { } a || !IsBlow(a) || Ended(a, a)))
            throw new InvalidOperationException($"the bot is still busy with {running?.SequenceName} after {ToEnd} s");
    }

    private async Task SceneOver(LabBotInfo b, string op)
    {
        if (!await Until(b, op, 30, () => _watched.TryGetValue(b.Id, out var w) && w.Free))
            throw new InvalidOperationException($"{op}: bot {b.Id} '{b.Name}' is not ready to play after 30 s (states: {TryStates(b.Entity)})");
    }

    // ---- waiting and looking ----

    /// <summary>Steps until <paramref name="done"/>, at most <paramref name="seconds"/> of the game's clock; whether it came.</summary>
    private async Task<bool> Until(LabBotInfo b, string op, double seconds, Func<bool> done)
    {
        var end = _clock + seconds;
        while (true)
        {
            StillThere(b, op);
            if (done()) return true;
            if (_clock >= end) return false;
            await Context.Scheduler.NextTick();
        }
    }

    private async Task Steps(LabBotInfo b, int steps)
    {
        for (var i = 0; i < steps; i++) await Context.Scheduler.NextTick();
        StillThere(b, "swing");
    }

    // what the camera is turned to: an entity's middle (a metre above its feet), or a place
    private static Func<WorldPosition?>? TargetOf(JsonObject rq)
    {
        if (rq["target"] is not null)
        {
            var target = FixtureTarget(rq);
            return () => World.TryGetPosition(target, out var p) ? p with { Y = p.Y + 1 } : null;
        }
        if (rq["at"] is not JsonArray { Count: 3 } at) return null;
        var place = new WorldPosition(at[0]!.GetValue<double>(), at[1]!.GetValue<double>(), at[2]!.GetValue<double>());
        return () => place;
    }

    // the game sends a blow at the selected target, else along the camera (a bot selects none)
    private static void LookAt(LabBotInfo b, WorldPosition at)
    {
        if (!World.TryGetPosition(b.Entity, out var feet)) return;
        var eye = feet with { Y = feet.Y + 1.7 };
        double dx = at.X - eye.X, dy = at.Y - eye.Y, dz = at.Z - eye.Z;
        var pitch = Math.Atan2(-dy, Math.Sqrt(dx * dx + dz * dz));
        LabBots.SetCamera(b.Id, eye, Quaternion.CreateFromYawPitchRoll((float)Math.Atan2(dx, dz), (float)pitch, 0));
    }
}
