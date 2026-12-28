// SPDX-License-Identifier: MIT
// Lab probe for combat.guard-and-combo.
//   gcl caps                  what this server can do
//   gcl blow <amount> <dx> <dz>   one melee blow at the caller from that side; the caller's guard may take it
//   gcl parry <drain>         puts the game's own ParryEvent into the server's step, as a player's parry does. A bot has no game that parries.
//   gcl enemy                 a wolf 2.5 m from the caller; an EMF mod's order sends it at them. gcl away takes it away
//   gcl combo <name> <blows>  taps the attack button until that many blows began, and tells how far each had played when the next one came
//   gcl rule <factor|clear>   ComboHandover's default
// Every HitBlockedEvent and AttackParriedEvent is one line BLOCK or PARRY, whoever's it is: a listener that a reload left behind would write its own.
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace GuardComboLab;

public sealed class GuardComboLabMod : Mod
{
    private const string Me = "guard-combo-lab";
    private readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> _parries = new();
    private readonly string _load = Guid.NewGuid().ToString("N")[..6];
    private IDisposable? _program;
    private EntityId _enemy;
    private Tapper? _tapper;
    private readonly JsonArray _did = [];
    private string _doing = "";

    public override void OnLoad()
    {
        Events.On<HitBlockedEvent>(e => Tell("BLOCK", new()
        {
            ["load"] = _load, ["blocker"] = e.Blocker.Value, ["attacker"] = e.Attacker.Value, ["stamina"] = e.StaminaCost, ["broken"] = e.GuardBroken,
            ["player"] = e.IsPlayer, ["step"] = e.Step,
        }));
        Events.On<AttackParriedEvent>(e => Tell("PARRY", new()
        {
            ["load"] = _load, ["parrier"] = e.Parrier.Value, ["attacker"] = e.Attacker.Value, ["drain"] = e.StaminaDrain, ["player"] = e.IsPlayer, ["step"] = e.Step,
        }));
        _program = EcsPrograms.Bind("parry", ctx =>
        {
            if (_parries.TryPeek(out var data) && ctx.EmitEvent("ParryEvent", data)) _parries.TryDequeue(out _);
        });
        Context.Tick.Pre += Before;
        Context.Tick.Post += After;
        Commands.Register("gcl", OnCommand, usage: "<caps|blow|parry|enemy|away|combo|rule>", description: "Guard and combo lab");
    }

    public override void OnUnload()
    {
        if (!_enemy.IsNone) Spawn.Destroy(_enemy);
    }

    private void Tell(string kind, JsonObject what) => Log.Info($"{Me}: {kind} {what.ToJsonString()}");

    private void Before(in TickInfo tick) => _tapper?.Press();

    private void After(in TickInfo tick)
    {
        _tapper?.Look();
        if (_enemy.IsNone || _did.Count >= 60 || !Creatures.Of(_enemy).Exists) return;
        // what the creature does: whom it is after, and its action. Two creatures that never struck told nothing of why
        var (c, a) = (Creatures.Of(_enemy), Abilities.SequenceOf(_enemy));
        var now = $"{c.State}, after {c.Target.Value}, {(a is { Sequence: not 0 } s ? Content.Sequences.Get($"0x{s.Sequence:x8}")?.Name ?? $"0x{s.Sequence:x8}" : "nothing")}";
        if (now == _doing) return;
        _doing = now;
        _did.Add(new JsonArray(tick.Step, now));
    }

    private void OnCommand(CommandContext ctx) => _ = Run([.. ctx.Args], ctx.Source.Player);

    private async Task Run(string[] args, EntityId player)
    {
        try
        {
            if (player.IsNone) throw new InvalidOperationException("no player asked");
            switch (args.FirstOrDefault())
            {
                case "caps":
                    Tell("CAPS", new()
                    {
                        ["blocks"] = Combat.Status?.Blocks, ["parries"] = Combat.Status?.Parries, ["handover"] = ComboHandover.Available,
                        ["authority"] = ComboHandover.Status.Authority, ["why"] = ComboHandover.Status.Reason,
                        ["default"] = ComboHandover.GetDefault(), ["load"] = _load,
                    });
                    break;
                case "blow":
                    await Blow(player, int.Parse(args[1], CultureInfo.InvariantCulture), Num(args[2]), Num(args[3]));
                    break;
                case "parry":
                    await Parry(player, int.Parse(args[1], CultureInfo.InvariantCulture));
                    break;
                case "enemy":
                    var at = World.Position(player) ?? throw new InvalidOperationException("no position");
                    _enemy = await Spawn.Entity("Enemy_Wildbeast_Wolf_earlygame", at with { X = at.X + 2.5f, Y = at.Y + 0.3 }, 0f,
                        new SpawnOptions { Tag = Me, Flags = SpawnFlags.Transient | SpawnFlags.NoTrack });
                    await Steps(120);  // it takes no order while it appears
                    Tell("ENEMY", new()
                    {
                        ["entity"] = _enemy.Value, ["faction"] = World.ReadBytes(_enemy, "Faction") is { } f ? Convert.ToHexString(f) : null,
                        ["players_faction"] = World.ReadBytes(player, "Faction") is { } g ? Convert.ToHexString(g) : null,
                    });
                    break;
                case "away":
                    Tell("BEAST", new() { ["entity"] = _enemy.Value, ["did"] = _did.DeepClone(), ["health"] = Combat.TryGetHealth(player, out var h) ? h.Current : null });
                    _did.Clear();
                    _doing = "";
                    if (!_enemy.IsNone) Spawn.Destroy(_enemy);
                    _enemy = default;
                    Combat.Heal(player, 100000);
                    break;
                case "combo":
                    await Combo(player, args[1], int.Parse(args[2], CultureInfo.InvariantCulture));
                    break;
                case "rule":
                    if (args[1] == "clear") ComboHandover.ClearDefault();
                    else ComboHandover.SetDefault(Num(args[1]));
                    Tell("RULE", new() { ["asked"] = args[1], ["default"] = ComboHandover.GetDefault(), ["player"] = ComboHandover.Get(player) });
                    break;
                default:
                    throw new ArgumentException($"unknown: {string.Join(' ', args)}");
            }
            Log.Info($"{Me}: DONE");
        }
        catch (Exception e)
        {
            Log.Info($"{Me}: FAILED {e.GetType().Name}: {e.Message}");
        }
    }

    private static double Num(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task Blow(EntityId player, int amount, double dx, double dz)
    {
        var at = World.Position(player) ?? throw new InvalidOperationException("no position");
        var hit = await Combat.DamageOfKind(player, amount, DamageType.Blunt, default,
            new DamageOptions { Blockable = true, BlockFrom = new WorldPosition(at.X + dx, at.Y + 1, at.Z + dz) });
        await Steps(6);  // the event comes a step after the hit
        Tell("BLOW", new()
        {
            ["amount"] = amount, ["state"] = hit.State.ToString(), ["blocked"] = hit.Blocked, ["reason"] = hit.Reason,
            ["before"] = hit.HealthBefore, ["after"] = hit.HealthAfter, ["guard"] = PlayerStates.Is(player, PlayerStateId.Blocking),
        });
        Combat.Heal(player, 100000);
    }

    private async Task Parry(EntityId player, int drain)
    {
        var type = GameTypes.Find("ParryEvent") ?? throw new InvalidOperationException("this game build has no ParryEvent");
        var attacker = _enemy.IsNone ? player : _enemy;
        var data = new byte[type.Size];
        Put("attackerEntityId", attacker.Value);
        Put("blockerEntityId", player.Value);
        Put("staminaDrain", (uint)drain);
        _parries.Enqueue(data);
        for (var i = 0; i < 60 && !_parries.IsEmpty; i++) await Context.Scheduler.NextTick();
        if (!_parries.IsEmpty) throw new InvalidOperationException("the game took no ParryEvent within 60 steps: the program does not run, or its stream is full");
        await Steps(6);
        Tell("SENT", new() { ["parrier"] = player.Value, ["attacker"] = attacker.Value, ["drain"] = drain });

        void Put(string field, uint value) =>
            BitConverter.TryWriteBytes(data.AsSpan(type.Field(field)?.Offset ?? throw new InvalidOperationException($"ParryEvent has no {field}"), 4), value);
    }

    private async Task Combo(EntityId player, string name, int blows)
    {
        if (_tapper is not null) throw new InvalidOperationException("a combo runs already");
        var tapper = _tapper = new Tapper(player, blows);
        try
        {
            for (var i = 0; i < 2400 && !tapper.Done; i++) await Context.Scheduler.NextTick();
        }
        finally
        {
            tapper.Stop();
            _tapper = null;
        }
        Tell("COMBO", new() { ["name"] = name, ["began"] = tapper.Began, ["blows"] = tapper.Told });
        for (var i = 0; i < 180 && PlayerStates.Read(player)?.Action is { } a && a.Played < a.Length; i++) await Context.Scheduler.NextTick();
        await Steps(20);
    }

    /// <summary>The attack button of a bot, tapped quickly: the bits a player's own game makes of it (mods/tests/lab-agent/Buttons.cs has the rules).</summary>
    private sealed class Tapper
    {
        private const int Down = 2, Period = 6;  // steps
        private readonly EntityId _bot;
        private readonly int _wanted, _word;
        private readonly ulong _down, _up;
        private int _step;
        private PlayerAction? _last;

        public Tapper(EntityId bot, int wanted)
        {
            _bot = bot;
            _wanted = wanted;
            var client = GameTypes.Find("PlayerInput")?.Field("fromClient") ?? throw new InvalidOperationException("no PlayerInput.fromClient");
            _word = client.Offset + (client.Type.Resolved.Field("digitalInput")?.Offset ?? throw new InvalidOperationException("no digitalInput"));
            var bits = GameTypes.Find("PlayerInputType")?.EnumValues.ToDictionary(v => v.Name, v => (int)v.Value) ?? throw new InvalidOperationException("no PlayerInputType");
            ulong Mask(params string[] names) => names.Aggregate(0UL, (all, n) => all | 1UL << bits[n]);
            _down = Mask("MainhandAction", "RangedCombatShoot");
            _up = Mask("MainhandAction_Release", "MainhandAction_Tap", "RangedCombatShoot_Tap");
        }

        public JsonArray Told { get; } = [];
        public int Began { get; private set; }
        public bool Done => Began > _wanted;

        public void Press()
        {
            if (!Done) Write(_step++ % Period < Down ? _down : _up);
        }

        public void Stop() => Write(0);

        private void Write(ulong on)
        {
            if (World.ReadBytes(_bot, "PlayerInput") is not { } input) return;
            var held = BitConverter.ToUInt64(input, _word);
            World.WriteRaw(_bot, "PlayerInput", _word, (held & ~(_down | _up)) | on);
        }

        /// <summary>After each step: when another blow began, how long the one before had been running.</summary>
        public void Look()
        {
            if (Done || PlayerStates.Read(_bot)?.Action is not { } now) return;
            if (now.Trigger is not (PlayerStateId.ActionPrimary or PlayerStateId.ActionPrimary_Tap or PlayerStateId.ActionPrimary_Hold or PlayerStateId.ActionHeavy)) return;
            if (_last is { } was && was.Sequence == now.Sequence && was.TriggerTime == now.TriggerTime) { _last = now; return; }
            if (_last is { } over)
                Told.Add(new JsonObject
                {
                    ["sequence"] = over.SequenceName, ["next"] = now.SequenceName, ["ms"] = Math.Round((now.TriggerTime - over.TriggerTime) / 1e6),
                    ["played"] = Math.Round(over.Played.TotalMilliseconds), ["length"] = Math.Round(over.Length.TotalMilliseconds),
                });
            _last = now;
            Began++;
        }
    }
}
