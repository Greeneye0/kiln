// SPDX-License-Identifier: MIT
// Lab only (0.2.0-dev.33.23): Players.Revive, the "revives" block effect and the downed/revived/gave-up events on a running
// dedicated server, with two lab bots (this mod calls LabBots.Join). It prints "revive-test: PASS|FAIL|INFO ..." and
// "revive-test: done" to kiln.log:
//  - the rows players.revive and combat.revives, and CombatStatus.Revives;
//  - a revive of a player who is standing answers "not downed";
//  - Ash goes down (Combat.Kill): Players.IsDowned, PlayerDownedEvent; Birch, who holds no revive, revives nobody
//    (Players.ReviveTargetOf: a lab bot cannot hold Interact, so only the empty answer is checked);
//  - Birch revives Ash from code (Players.Revive(ash, 0.5, birch)): the result, Ash's health half its maximum, the dead state
//    gone, PlayerRevivedEvent (kind KilnRevive) naming Birch, no PlayerGaveUpEvent;
//  - Ash down again: Birch casts the block spell "resurrection" (around, friends, revives 0.6): Ash's health 60%;
//  - two revives in the same step: one revives, the other is "not downed"; one PlayerRevivedEvent;
//  - a revive and a health write (Combat.SetHealth) in the same step: whichever the game takes first, Ash is up once, with
//    one PlayerRevivedEvent (KilnRevive or Heal) and no give-up; the log says which came first;
//  - a heal (Combat.Heal, a quarter of the maximum) of a downed Ash: up where they lay, PlayerRevivedEvent kind Heal
//    after PlayerGaveUpEvent.WindowSteps, no give-up (owner 12-20: any heal stands a downed player up); the log says
//    which action Ash runs when back (a heal must not read as the game's respawn sequence);
//  - a give-up: a lab bot cannot press the game's Respawn, so the stand-in is what Kiln reads of one, a health write then a
//    teleport of Ash in the window after the Dead state clears (Teleport.To, kiln.gameplay's TeleportEvent; Kiln's teleport
//    refuses a downed player, "the entity is dead"): PlayerGaveUpEvent, no heal.
using System.Diagnostics;
using Kiln;

namespace ReviveTest;

public sealed class ReviveTestMod : Mod
{
    private const string Me = "revive-test";
    private int _pass, _fail;
    private readonly List<string> _events = [];

    public override void OnLoad()
    {
        Blocks.Define("resurrection", new AbilityBlock
        {
            Name = "Resurrection",
            Delivery = new AroundBlock { Radius = 8, Affects = AreaAffects.Friends, Effects = [new EffectBlock { Revives = new PlayerReviveBlock { Health = 0.6 } }] },
        });
        Events.On<PlayerDownedEvent>(e => Saw($"downed {e.Player.Value} killer {e.Killer.Value} origin {e.Origin} step {e.Step}"));
        Events.On<PlayerRevivedEvent>(e => Saw($"revived {e.Player.Value} by {e.Reviver.Value} kind {e.Kind} health {e.Health}/{e.HealthMax} step {e.Step} at {e.Position}"));
        Events.On<PlayerGaveUpEvent>(e => Saw($"gaveup {e.Player.Value} health {e.Health}/{e.HealthMax} step {e.Step} downed {e.DownedStep}"));
        Events.On<PlayerRespawnEvent>(e => Saw($"respawn {e.Player.Value} health {e.Health}/{e.HealthMax} step {e.Step}"));
        _ = Run();
    }

    private void Saw(string what)
    {
        lock (_events) _events.Add(what);
        Info("event " + what);
    }

    private List<string> Seen(string prefix)
    {
        lock (_events) return _events.Where(e => e.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }

    private void Info(string s) => Log.Info($"{Me}: INFO {s}");

    private bool Check(bool ok, string what)
    {
        if (ok) _pass++; else _fail++;
        Log.Info($"{Me}: {(ok ? "PASS" : "FAIL")} {what}");
        return ok;
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private static string Hp(EntityId p) => Combat.TryGetHealth(p, out var h) ? h.ToString() : "?";

    private async Task Run()
    {
        try
        {
            var sw = Stopwatch.StartNew();
            while (!Spawn.WorldRunning && sw.Elapsed.TotalSeconds < 300) await Steps(1);
            await Steps(25 * 30);  // a bot that joins while the world still settles can fail its loading
            var ash = await Bot("Revive Ash");
            var birch = await Bot("Revive Birch");
            if (ash.IsNone || birch.IsNone) return;
            // the intro a ready bot plays (17.7 s) holds the game's spawning state: wait it out
            var intro = Stopwatch.StartNew();
            while (intro.Elapsed.TotalSeconds < 25) await Steps(10);
            if (World.Position(ash) is { } at)
            {
                var tp = await Teleport.To(birch, new WorldPosition(at.X + 2, at.Y, at.Z));
                Info($"birch beside ash: {tp}");
            }
            await Steps(10);
            Info($"ash {ash} at {World.Position(ash)} hp {Hp(ash)}; birch {birch} at {World.Position(birch)} hp {Hp(birch)}");
            await Scenarios(ash, birch);
        }
        catch (Exception e) { Check(false, "threw: " + e); }
        finally { Log.Info($"{Me}: done pass={_pass} fail={_fail}"); }
    }

    private async Task<EntityId> Bot(string name)
    {
        var sw = Stopwatch.StartNew();
        LabBotInfo? info = null;
        var id = 0;
        for (var attempt = 0; attempt < 3 && info is not { InGame: true }; attempt++)
        {
            if (id != 0) try { LabBots.Leave(id, drop: true); } catch (ArgumentException) { }
            id = LabBots.Join(attempt == 0 ? name : $"{name} {attempt}");
            var start = sw.Elapsed.TotalSeconds;
            while (sw.Elapsed.TotalSeconds - start < 120 && (info = LabBots.Info(id)) is not ({ InGame: true } or { Ended: true })) await Steps(10);
            Info($"{name} join {attempt}: {info}");
        }
        if (!Check(info is { InGame: true }, $"{name} is in game: {info}")) return EntityId.None;
        LabBots.SetReady(id);
        return info!.Entity;
    }

    private async Task<bool> Down(EntityId who, string what)
    {
        var kill = await Combat.Kill(who);
        for (var i = 0; i < 60 && !Players.IsDowned(who); i++) await Steps(1);
        return Check(Players.IsDowned(who), $"{what}: the player is downed after Combat.Kill ({kill.State}): hp {Hp(who)}");
    }

    private static bool Near(int hp, int max, double share) => Math.Abs(hp - max * share) <= 1;

    // the player's current action: Kiln.Combat reads its sequence (Player_Respawn) to tell the game's respawn; the trigger
    // is logged to learn whether a heal's stand-up uses the trigger Respawn too
    private static string Action(EntityId p) => PlayerStates.Read(p) is { } s
        ? $"sequence '{s.Action?.SequenceName}' trigger Respawn {s.Check(PlayerStateId.ActionRespawn)}"
        : "not read";

    private async Task Scenarios(EntityId ash, EntityId birch)
    {
        // 0. the rows
        var row = Capabilities.Get(Players.ReviveCapability);
        Check(row.State == CapabilityState.Available, $"players.revive: {row.State} {row.Reason} {row.ReasonText}");
        var revives = Capabilities.Get("combat.revives");
        Check(revives.State == CapabilityState.Available && Combat.Status is { Revives: true },
            $"combat.revives: {revives.State} {revives.ReasonText}; CombatStatus.Revives {Combat.Status?.Revives}");

        // 1. standing: not downed
        Check(!Players.IsDowned(ash), "ash is not downed while standing");
        var standing = await Players.Revive(ash, 0.5f, birch);
        Check(!standing.Ok && standing.Reason?.Contains("not downed") == true, $"a revive of a standing player: {standing}");

        // 2. down, then revived from code at half health
        if (!await Down(ash, "code revive")) return;
        await Steps(3);
        Check(Seen($"downed {ash.Value} ").Count == 1, $"PlayerDownedEvent for ash: {string.Join(" | ", Seen("downed"))}");
        var held = Players.ReviveTargetOf(birch);
        Check(held.IsNone, $"birch holds no revive: Players.ReviveTargetOf(birch) = {held} (birch {PlayerStates.Check(birch, PlayerStateId.ReviveReviving)} reviving)");
        var r = await Players.Revive(ash, 0.5f, birch);
        Info($"Players.Revive(ash, 0.5, birch): {r}");
        Check(r.Ok, $"the revive ran: {r}");
        Check(Near(r.Health, r.HealthMax, 0.5), $"ash's health is half its maximum: {r.Health}/{r.HealthMax}");
        for (var i = 0; i < 30 && Players.IsDowned(ash); i++) await Steps(1);
        Check(!Players.IsDowned(ash), $"ash is no longer downed: hp {Hp(ash)}");
        for (var i = 0; i < 30 && Seen($"revived {ash.Value} ").Count == 0; i++) await Steps(1);
        Check(Seen($"revived {ash.Value} by {birch.Value} kind KilnRevive ").Count == 1, $"PlayerRevivedEvent (KilnRevive) names birch: {string.Join(" | ", Seen("revived"))}");
        await Steps(PlayerGaveUpEvent.WindowSteps + 10);
        Check(Seen("gaveup").Count == 0, $"no PlayerGaveUpEvent after a revive: {string.Join(" | ", Seen("gaveup"))}");
        Check(Seen("revived").Count == 1, $"and no heal after it: {string.Join(" | ", Seen("revived"))}");

        // 3. down again, revived by the block spell (around 8 m, friends, revives 0.6) Birch casts
        if (!await Down(ash, "spell revive")) return;
        await Steps(3);
        var cast = Abilities.Cast(birch, $"{Me}:resurrection");
        Info($"birch casts resurrection: {cast.Ok} {cast.Reason}");
        for (var i = 0; i < 90 && Players.IsDowned(ash); i++) await Steps(1);
        await Steps(5);
        var spell = Combat.TryGetHealth(ash, out var sh) ? sh : default;
        Check(!Players.IsDowned(ash) && Near(spell.Current, spell.Max, 0.6), $"the spell revives ash at 60%: {spell} downed {Players.IsDowned(ash)}");
        Check(Seen($"revived {ash.Value} by {birch.Value} kind KilnRevive ").Count == 2, $"and PlayerRevivedEvent (KilnRevive) names the caster: {string.Join(" | ", Seen("revived"))}");

        // 4. two revives in one step: one revives, the other stands down
        if (!await Down(ash, "two revives")) return;
        await Steps(3);
        var before = Seen("revived").Count;
        var a = Players.Revive(ash, 0.3f, birch);
        var b = Players.Revive(ash, 0.9f, birch);
        var (ra, rb) = (await a, await b);
        Info($"same step: {ra} | {rb}");
        Check(ra.Ok != rb.Ok, $"exactly one of two revives in one step revives: {ra.Ok} {rb.Ok}");
        Check((ra.Ok ? rb : ra).Reason?.Contains("not downed") == true, $"the other is not downed: {(ra.Ok ? rb : ra).Reason}");
        await Steps(20);
        Check(Seen("revived").Count == before + 1, $"one PlayerRevivedEvent: {string.Join(" | ", Seen("revived").Skip(before))}");

        // 5. a revive and a health write in one step: whichever the game takes first, up once, one event, no give-up
        if (!await Down(ash, "revive and write")) return;
        await Steps(3);
        before = Seen("revived").Count;
        var gaveBefore = Seen("gaveup").Count;
        var both = Players.Revive(ash, 0.5f, birch);
        var max = Combat.TryGetHealth(ash, out var h5) ? h5.Max : 100;
        Combat.SetHealth(ash, max);
        var r5 = await both;
        Info($"revive with a health write in the same step: {r5}; hp {Hp(ash)} ({(r5.Ok ? "the revive ran first" : "the write ran first")})");
        Check(r5.Ok || r5.Reason?.Contains("not downed") == true, $"the revive ran or stood down: {r5}");
        await Steps(PlayerGaveUpEvent.WindowSteps + 20);
        var back5 = Seen("revived").Skip(before).ToList();
        Check(!Players.IsDowned(ash) && back5.Count == 1 && back5[0].Contains(r5.Ok ? " kind KilnRevive " : " kind Heal "),
            $"one PlayerRevivedEvent of the kind that won: {string.Join(" | ", back5)}");
        Check(Seen("gaveup").Count == gaveBefore, "no PlayerGaveUpEvent");

        // 6. a heal of a downed player stands them up where they lay (owner 12-20)
        if (!await Down(ash, "heal")) return;
        await Steps(3);
        before = Seen("revived").Count;
        var lay = World.Position(ash);
        var healed = Combat.Heal(ash, max / 4);
        Info($"Combat.Heal(ash, {max / 4}) = {healed}; hp {Hp(ash)}");
        for (var i = 0; i < 30 && Players.IsDowned(ash); i++) await Steps(1);
        Info($"ash's action when back from a heal: {Action(ash)}");
        var h6 = Combat.TryGetHealth(ash, out var hh6) ? hh6 : default;
        Check(!Players.IsDowned(ash) && h6.Current >= 1, $"the heal stood ash up: {h6} downed {Players.IsDowned(ash)}; at {World.Position(ash)} (lay at {lay})");
        await Steps(2);
        Check(Seen("revived").Count == before, "no PlayerRevivedEvent before its window (a revive or a respawn's teleport may still come)");
        await Steps(PlayerGaveUpEvent.WindowSteps + 10);
        var back6 = Seen("revived").Skip(before).ToList();
        Check(back6.Count == 1 && back6[0].StartsWith($"revived {ash.Value} by 0 kind Heal ", StringComparison.Ordinal),
            $"PlayerRevivedEvent kind Heal, no reviver: {string.Join(" | ", back6)}");
        Check(Seen("gaveup").Count == gaveBefore, "no PlayerGaveUpEvent for a heal");

        // 7. a give-up as Kiln reads one (a lab bot cannot press the game's Respawn): health back, then a teleport in the
        //    window after the Dead state clears (Kiln reads a teleport while down or in that window as the respawn's; a
        //    teleport of a downed player is refused: "the entity is dead", lab 12-20)
        if (!await Down(ash, "give up")) return;
        await Steps(3);
        before = Seen("revived").Count;
        var p7 = World.Position(ash);
        Combat.SetHealth(ash, max);
        for (var i = 0; i < PlayerGaveUpEvent.WindowSteps / 2 && Players.IsDowned(ash); i++) await Steps(1);
        if (p7 is { } at7)
        {
            var tp = await Teleport.To(ash, new WorldPosition(at7.X + 20, at7.Y, at7.Z));
            Info($"teleport of ash back from down: {tp}; downed {Players.IsDowned(ash)}");
        }
        for (var i = 0; i < 30 && Seen($"gaveup {ash.Value} ").Count == 0; i++) await Steps(1);
        Check(Seen($"gaveup {ash.Value} ").Count == gaveBefore + 1, $"PlayerGaveUpEvent: {Seen("gaveup").LastOrDefault()}");
        await Steps(PlayerGaveUpEvent.WindowSteps + 10);
        Check(Seen("revived").Count == before, $"and no heal: {string.Join(" | ", Seen("revived").Skip(before))}");
        Info($"respawn events: {string.Join(" | ", Seen("respawn"))}");
    }
}
