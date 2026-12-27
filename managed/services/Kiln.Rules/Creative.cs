// SPDX-License-Identifier: MIT
// Creative mode: the "creative" rules preset for one player, for the session, and its /creative command. Both are
// Kiln's (this service loads on dedicated servers and in every game client), so the command is there wherever a world
// is hosted: a dedicated server, a game hosting a co-op world, or a world played offline.
namespace Kiln;

/// <summary>
/// Creative mode for one player: the <c>creative</c> preset (<see cref="Rules.Preset"/>: Kiln's own, or the server's
/// <c>&lt;configDir&gt;/rules/creative.json</c>) applied as a Kiln rule set for the session. It ends with
/// <see cref="Set"/> off, when the player leaves, or when the world closes. Tick thread.
/// </summary>
[ServerOnly]
public static partial class Creative
{
    /// <summary>The preset's name.</summary>
    public const string PresetName = "creative";

    /// <summary>The command's permission node (level Admin; a hosted world's host and the console have it).</summary>
    public const string PermissionNode = "kiln.command.creative";

    private static readonly Dictionary<EntityId, RuleSet> Sets = new();

    /// <summary>Whether <paramref name="player"/> is in creative mode.</summary>
    public static bool IsOn(EntityId player) => Sets.TryGetValue(player, out var s) && s.Active;

    /// <summary>The players in creative mode.</summary>
    public static IReadOnlyList<EntityId> Players => Sets.Where(kv => kv.Value.Active).Select(kv => kv.Key).ToArray();

    /// <summary>Turns creative mode on or off for <paramref name="player"/>. On is refused (Ok false, with why) for a
    /// player whose game has no Kiln with the rules channel: flight and building need it. Since 1.0 also for a mod that has
    /// already unloaded (its own unload code, or a thread, timer or await of it that still runs); off still works then. The
    /// player is told in chat.</summary>
    [TickThreadOnly]
    public static CreativeResult Set(EntityId player, bool on)
    {
        // as NoClip.Set: a late call turns nothing on and does not throw; the retired instance gets 33.23's checks below first
        ModContext? asker = null;
        if (on && !ModContext.TryCallerOrRetired("Creative.Set", out asker)) return Unloaded(player);
        Game.AssertTickThread();
        var name = NameOf(player);
        if (!on)
        {
            Defaults.Remove(player);
            FlameChecked.Remove(player);
            if (!Sets.Remove(player, out var set) || !set.Active) return new(true, false, $"{name} is not in creative mode.");
            set.Dispose();
            PredictionHistory.AddForHost(HistoryKind.Mode, player, "(creative off)");
            CreativeServer.Push(player);
            Tell(player, "Creative mode is off: the game's own costs, vitals and flight rules are back. A flight outside a base ends and sets you down on the ground.");
            return new(true, false, $"Creative mode off for {name}.");
        }
        if (IsOn(player)) return new(true, true, $"{name} is already in creative mode.");
        var client = Rules.ClientOf(player);
        if (client is not (RulesClient.Kiln or RulesClient.Host or RulesClient.Simulated))
            return new(false, false, client switch
            {
                RulesClient.Pending => $"{name}'s game is still joining; try again in a moment.",
                RulesClient.KilnWithoutRules => $"{name}'s Kiln is too old for creative mode (it has no {Rules.ChannelName} channel): flight and building need it.",
                _ => $"{name}'s game has no Kiln: creative mode needs Kiln in the player's game for flight and building.",
            });
        PlayerRules rules;
        try
        {
            rules = PlayerRules.CreativeExtras.With(Rules.Preset(PresetName) ?? PlayerRules.Creative);
        }
        catch (System.Text.Json.JsonException e)
        {
            return new(false, false, $"the creative preset is broken: {e.Message}");
        }
        if (asker is { Alive: false } && ModContext.LateCall("Creative.Set", asker)) return Unloaded(player);
        // Kiln's rule set, whoever asked: it outlives the mod or tool that turned it on
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        RuleSet? made = null;
        try
        {
            rules = WithBoostStrength(rules, BoostApplied(player, rules));  // the glider boost strength the player picked
            Defaults[player] = rules;
            // Capture before resolution so even a fully excluded/capped preset tracks Creative's player lifetime.
            Rules.Apply(RuleScope.ForPlayer(player), rules, null, PresetName, set => Sets[player] = made = set, null);
        }
        catch
        {
            Sets.Remove(player);
            Defaults.Remove(player);
            made?.Dispose();
            throw;
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
        if (made is not null) ApplyChoices(player, made);  // what the player switched on or off before (kept)
        var flame = made is not null ? FlameDefault(player) : null;
        var now = RulesRuntime.Fresh(player);
        PredictionHistory.AddForHost(HistoryKind.Mode, player, "(creative on)");
        CreativeServer.Push(player);
        Tell(player, $"Creative mode is on: {Describe(player, now)}. For throwaway or creative worlds: turning it on grants no levels, XP or unlocks (taking Skill Point in the menu grants skill points)." +
                     (flame is not null ? " " + flame : ""));
        return new(true, true, $"Creative mode on for {name}: {Describe(player, now, name + "'s")}" +
                               (now.Denied.Count > 0 ? $" (this server's rules.json denies {string.Join(", ", now.Denied)})" : "") +
                               (CreativeFlame.SwitchedOff is { } off ? $". {off}." : "") + (flame is not null ? ". " + flame : ""));
    }

    // The answer to a mod that already unloaded (the players in creative mode are the tick thread's: elsewhere On is false).
    private static CreativeResult Unloaded(EntityId player) =>
        new(false, Game.IsTickThread && IsOn(player), $"Creative mode stays as it is for {NameOf(player)}: the mod that asked has unloaded.");

    /// <summary>Sets how <paramref name="player"/>'s character flies in creative mode (<see cref="PlayerRules.CharacterFlight"/>
    /// on their creative rule set). Refused unless they are in creative mode; the server's <c>rules.json</c>
    /// (<c>allowCharacterFlight</c>, on by default since 0.2.0-dev.33.27) and the build's hooks decide whether it takes effect.</summary>
    [TickThreadOnly]
    public static CreativeResult SetFlight(EntityId player, CharacterFlightMode mode)
    {
        Game.AssertTickThread();
        var name = NameOf(player);
        if (!Enum.IsDefined(mode)) return new(false, IsOn(player), "unknown flight mode");
        if (!Sets.TryGetValue(player, out var set) || !set.Active) return new(false, false, $"{name} is not in creative mode.");
        if (mode != CharacterFlightMode.Off && !RulesRuntime.CanPredictFlight(player))
            return new(false, true, $"Character flight stays off for {name}: their game has not confirmed matching flight hooks.");
        var restore = Defaults.GetValueOrDefault(player) ?? set.Rules;
        if (mode != CharacterFlightMode.Off)
        {
            if (restore.CharacterFlight == CharacterFlightMode.Off)
                return new(false, true, "Character flight is excluded by the Creative preset.");
            var requested = restore with { CharacterFlight = mode };
            if (LockReason(player, set, CreativeEffects.Find("character-flight")!, requested) is { } why)
                return new(false, true, why);
        }
        Update(set, mode == CharacterFlightMode.Off
            ? CreativeEffects.Find("character-flight")!.Edit(set.Rules, restore, false)
            : set.Rules with { CharacterFlight = mode });
        if (mode != CharacterFlightMode.Off) Defaults[player] = restore with { CharacterFlight = mode };
        CreativeServer.Push(player);
        var now = RulesRuntime.Fresh(player);
        if (mode != CharacterFlightMode.Off && now.CharacterFlight == CharacterFlightMode.Off)
        {
            var why = now.Denied.Contains("characterFlightUnavailable")
                ? "this game build has no character flight hooks"
                : "this server's rules.json does not allow it (allowCharacterFlight)";
            return new(false, true, $"Character flight stays off for {name}: {why}.");
        }
        Choose(player, "character-flight", mode != CharacterFlightMode.Off, mode);
        PredictionHistory.AddForHost(HistoryKind.Mode, player, mode == CharacterFlightMode.Off ? "(flight off)" : "(flight on)");
        RulesRuntime.Log(LogLevel.Info, $"creative: character flight for {name}: {mode}" + FlameFlightNote(name, mode != CharacterFlightMode.Off, log: true));
        return new(true, true, (mode switch
        {
            CharacterFlightMode.Unlimited => $"Character flight on for {name}: take off by jumping (or with the flight key, if picked in Settings > Kiln > Character flight), hold jump to climb, sneak to sink, sprint for speed; land by sinking onto the ground.",
            CharacterFlightMode.BuildingArea => $"Character flight on for {name} inside building areas: leaving one in the air ends the flight.",
            _ => $"Character flight off for {name}.",
        }) + FlameFlightNote(name, mode != CharacterFlightMode.Off, log: false));
    }

    /// <summary>One line on who is in creative mode and which hooks work on this build.</summary>
    public static string Status()
    {
        var line = CreativeStatusText.Line(Players.Select(NameOf).ToList(), Rules.Status()) + " " + CreativeStatusText.MapLine(MapRows());
        if (CreativeStatusText.BoostLine(BoostRows()) is { Length: > 0 } boost) line += " " + boost;
        if (CreativeFlame.Running) return CreativeFlame.Note + ". " + line;  // both run: the note says how they share
        return CreativeFlame.SwitchedOff is { } off ? off + ". " + line : line;
    }

    /// <summary>A world closed (a hosted session ends): its players' creative mode goes with it.</summary>
    internal static void Forget()
    {
        lock (MapReports) MapReports.Clear();
        Sets.Clear();
        Defaults.Clear();
        BoostWanted.Clear();
        FlameChecked.Clear();
        CreativeTools.WorldClosed();
        CreativeNet.WorldClosed();
    }

    // The map reveal each player's game reported (CreativeAsk.Map; the setting lives in the player's game, CreativeMap):
    // kept for their world and character, and in effect. For /creative status only.
    private static readonly Dictionary<EntityId, (int Kept, int Applied)> MapReports = new();

    internal static void NoteMap(EntityId player, int kept, int applied)
    {
        lock (MapReports)
        {
            if (kept == 0 && applied == 0) MapReports.Remove(player);
            else if (MapReports.Count < 1024 || MapReports.ContainsKey(player)) MapReports[player] = (kept, applied);
        }
    }

    internal static void ForgetMap(EntityId player)
    {
        lock (MapReports) MapReports.Remove(player);
    }

    private static List<(string Name, int Kept, int Applied)> MapRows()
    {
        KeyValuePair<EntityId, (int Kept, int Applied)>[] all;
        lock (MapReports) all = MapReports.ToArray();
        var rows = new List<(string, int, int)>();
        foreach (var (player, r) in all.OrderBy(kv => kv.Key.Value))
        {
            try
            {
                if (Kiln.Players.Find(player) is null) continue;  // left
            }
            catch (Exception)
            {
                // no player list here: say what was reported
            }
            rows.Add((NameOf(player), r.Kept, CreativeServer.MapAllowed(player) ? r.Applied : 0));
        }
        return rows;
    }

    // ------------------------------------------------------------------- kept choices, Creative Mode alongside ------

    /// <summary>The kept choices (<see cref="CreativeChoices"/>): &lt;configDir&gt;/rules/creative-choices.json.</summary>
    internal static CreativeChoices Choices = new(() => Path.Combine(RulesPresets.Folder, CreativeChoices.FileName))
    {
        Failed = why => RulesRuntime.Log(LogLevel.Warn, $"creative: kept choices not written ({why}); they hold for this session"),
    };

    // The players whose flight default (Creative Mode alongside) was looked at in this creative session.
    private static readonly HashSet<EntityId> FlameChecked = new();

    // The player chose an effect on or off: kept for the next time creative mode is turned on for them.
    private static void Choose(EntityId player, string effect, bool on, CharacterFlightMode? flight = null)
    {
        if (!Choices.Put(RulesRuntime.PlayerKeyOf(player), NameOf(player), effect, on, flight) && Choices.Problem is { } why)
            RulesRuntime.Log(LogLevel.Warn, $"creative: {NameOf(player)}'s choice of {effect} holds for this session only ({why})");
    }

    // Creative mode was turned on: the effects the player switched on or off before, as they left them. An effect the
    // server's rules now lock stays as the preset has it (said in the log).
    private static void ApplyChoices(EntityId player, RuleSet set)
    {
        if (Choices.Get(RulesRuntime.PlayerKeyOf(player)) is not { } kept) return;
        var applied = new List<string>();
        foreach (var effect in CreativeEffects.All)
        {
            if (!kept.Effects.TryGetValue(effect.Name, out var on)) continue;
            var restore = Defaults.GetValueOrDefault(player) ?? set.Rules;
            if (on && effect.Name == "character-flight" && kept.Flight is { } mode and not CharacterFlightMode.Off &&
                restore.CharacterFlight is not (null or CharacterFlightMode.Off))
                Defaults[player] = restore = restore with { CharacterFlight = mode };
            if (on && LockReason(player, set, effect, restore) is { } why)
            {
                RulesRuntime.Log(LogLevel.Info, $"creative: {NameOf(player)} kept {effect.Name} on, but it stays as the preset has it: {why}");
                continue;
            }
            var next = effect.Edit(set.Rules, restore, on);
            if (next != set.Rules) Update(set, next);
            applied.Add($"{effect.Name} {(on ? "on" : "off")}");
        }
        if (applied.Count > 0) RulesRuntime.Log(LogLevel.Info, $"creative: {NameOf(player)}'s kept choices: {string.Join(", ", applied)}");
    }

    // The flight effects: both mods would fly the character.
    private static readonly string[] FlightEffects = ["character-flight", "no-clip"];

    /// <summary>With Creative Mode (the Flame mod) in this game, every player in creative mode gets Kiln's one default
    /// for it once per creative session: Kiln's character flight and NoClip are off unless the player turned them on
    /// themselves (a kept choice), so only one mod flies them. Everything else stays as the player has it: which mod does
    /// the rest is theirs to pick with /creative effect. Tick thread (CreativeNet's tick, also for a late start).</summary>
    [TickThreadOnly]
    internal static void FlameDefaults()
    {
        if (!CreativeFlame.Running) return;
        foreach (var player in Players)
            if (!FlameChecked.Contains(player) && FlameDefault(player) is { } told)
            {
                Tell(player, told);
                CreativeServer.Push(player);
            }
    }

    // The default for one player (null: nothing to say). Turns Kiln's flight effects off unless the player chose them.
    private static string? FlameDefault(EntityId player)
    {
        if (!CreativeFlame.Running || !Sets.TryGetValue(player, out var set) || !set.Active || !FlameChecked.Add(player)) return null;
        var kept = Choices.Get(RulesRuntime.PlayerKeyOf(player));
        var name = NameOf(player);
        var off = new List<string>();
        var chosen = new List<string>();
        foreach (var effectName in FlightEffects)
        {
            var effect = CreativeEffects.Find(effectName)!;
            if (!effect.Requested(set.Rules)) continue;
            if (kept is not null && kept.Effects.TryGetValue(effectName, out var on) && on)
            {
                chosen.Add(effect.Label.ToLowerInvariant());
                continue;
            }
            var restore = Defaults.GetValueOrDefault(player) ?? set.Rules;
            var next = effect.Edit(set.Rules, restore, false);
            if (next != set.Rules) Update(set, next);
            off.Add(effect.Label.ToLowerInvariant());
        }
        if (off.Count > 0)
        {
            RulesRuntime.Log(LogLevel.Info, $"creative: Creative Mode (Flame) runs here too, so Kiln's {string.Join(" and ", off)} is off for " +
                                            $"{name}: Creative Mode's flight flies them (/creative effect character-flight on hands flight to Kiln)");
            return $"Creative Mode (the Flame mod) runs here too, so Kiln's {string.Join(" and ", off)} is off: Creative Mode's own " +
                   "flight flies you. To fly with Kiln instead, switch Creative Mode's flight off and use /creative effect character-flight on (kept).";
        }
        if (chosen.Count > 0)
        {
            RulesRuntime.Log(LogLevel.Info, $"creative: Creative Mode (Flame) runs here too; Kiln's {string.Join(" and ", chosen)} stays on for " +
                                            $"{name} (their choice): Kiln flies them");
            return $"Creative Mode (the Flame mod) runs here too; Kiln's {string.Join(" and ", chosen)} stays on as you chose, so Kiln flies " +
                   "you. Switch Creative Mode's flight off so only one mod flies you.";
        }
        return null;
    }

    // What the player is told (and the log) when they turn a flight effect on or off while Creative Mode runs.
    private static string FlameFlightNote(string name, bool on, bool log) => !CreativeFlame.Running ? ""
        : log ? on ? $" (Creative Mode runs too: Kiln flies {name} now, by their choice)" : $" (Creative Mode runs too: its flight flies {name})"
        : on ? " Creative Mode runs here too: Kiln flies you now; switch Creative Mode's flight off so only one mod flies you."
        : " Creative Mode runs here too: its own flight is yours to use.";

    /// <summary>A player's rules in one line as creative mode says them (the chat line, the command's reply, the menu):
    /// glider steering their game has not confirmed is said to be held back, since their glide flies as before.</summary>
    internal static string Describe(EntityId player, EffectiveRules rules, string whose = "your") =>
        rules + (rules.GlideSteer is not null && !RulesRuntime.CanPredictSteer(player)
            ? $" (glider steering held back: {whose} game has no steering hook, so the glide flies as before)"
            : "");

    private static string NameOf(EntityId e)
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

    private static void Tell(EntityId player, string text)
    {
        try
        {
            Chat.Tell(player, text);
        }
        catch (Exception)
        {
            // no chat (an offline world): the command's reply says it
        }
    }

    // ---------------------------------------------------------------------------------------- /creative ------

    private static int _registered;

    /// <summary>Adds <c>/creative</c> (once; Kiln's command, node <see cref="PermissionNode"/>, level Admin).</summary>
    internal static void RegisterCommand()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0) return;
        Commands.Register(Commands.Literal("creative").Requires(CommandPermission.Admin, PermissionNode)
            .Describe("creative mode: fly anywhere, build anywhere for free, instant mining, no damage, nothing runs out")
            .Executes(c => c.Reply(Run(c, Self(c), null)))
            .Then(Commands.Literal("on").Executes(c => c.Reply(Run(c, Self(c), true)))
                .Then(Commands.Argument("player", Arg.Player()).Executes(c => c.Reply(Run(c, c.Get<Player>("player").Entity, true)))))
            .Then(Commands.Literal("off").Executes(c => c.Reply(Run(c, Self(c), false)))
                .Then(Commands.Argument("player", Arg.Player()).Executes(c => c.Reply(Run(c, c.Get<Player>("player").Entity, false)))))
            .Then(Commands.Literal("status").Executes(c => c.Reply(Status()))
                .Then(Commands.Argument("player", Arg.Player()).Executes(c => c.Reply(EffectStatus(c.Get<Player>("player").Entity)))))
            .Then(Commands.Literal("effect").Executes(c => c.Reply(EffectStatus(Self(c))))
                .Then(Commands.Argument("effect", Arg.Word()).Executes(c => c.Reply(EffectStatus(Self(c), c.Get<string>("effect"))))
                    .Then(Commands.Literal("on").Executes(c => EffectCommand(c, Self(c), true))
                        .Then(Commands.Argument("player", Arg.Player()).Executes(c => EffectCommand(c, c.Get<Player>("player").Entity, true))))
                    .Then(Commands.Literal("off").Executes(c => EffectCommand(c, Self(c), false))
                        .Then(Commands.Argument("player", Arg.Player()).Executes(c => EffectCommand(c, c.Get<Player>("player").Entity, false))))))
            .Then(Commands.Literal("give").Describe("takes items from the catalogue for a player in creative mode")
                .Then(Commands.Argument("player", Arg.Player())
                    .Then(Commands.Argument("item", Arg.Item()).Executes(c => Give(c, 1, null))
                        .Then(Commands.Argument("count", Arg.Int(1, CreativeTools.MaxGive)).Executes(c => Give(c, c.Get<int>("count"), null))
                            .Then(Commands.Argument("level", Arg.Int(1, 100)).Executes(c => Give(c, c.Get<int>("count"), c.Get<int>("level"))))))))
            .Then(Commands.Literal("time").Describe("jumps the world's clock forward to a time of day")
                .Then(Commands.Argument("time", Arg.TimeOfDay()).Executes(c => c.Reply(Tools(c, CreativeTools.SetTime(c.Get<double>("time"), Who(c)))))))
            .Then(Commands.Literal("flight").Describe("character flight in creative mode: off, unlimited or buildingarea (the server's rules.json allows it)")
                .Then(Commands.Argument("mode", Arg.Enum<CharacterFlightMode>()).Executes(c => c.Reply(Tools(c, SetFlight(Self(c), c.Get<CharacterFlightMode>("mode")))))
                    .Then(Commands.Argument("player", Arg.Player())
                        .Executes(c => c.Reply(Tools(c, SetFlight(c.Get<Player>("player").Entity, c.Get<CharacterFlightMode>("mode"))))))))
            .Then(Commands.Literal("cycle").Describe("the day and night cycle: normal, stopped or fast")
                .Then(Commands.Argument("mode", Arg.Enum<TimeCycle>()).Executes(c => c.Reply(Tools(c, CreativeTools.SetCycle(c.Get<TimeCycle>("mode"), Who(c)))))))
            .Then(Commands.Argument("player", Arg.Player()).Executes(c => c.Reply(Run(c, c.Get<Player>("player").Entity, null)))),
            CommandPermission.Admin);
    }

    // A player runs it for themselves; on a game playing offline, the console acts as the host's character.
    private static void EffectCommand(CommandContext c, EntityId player, bool on) =>
        c.Reply(Tools(c, SetEffect(player, c.Get<string>("effect"), on)));

    private static EntityId Self(CommandContext c) =>
        c.Source.IsPlayer && !c.Source.Player.IsNone ? c.Source.Player : throw new CommandException("name a player: /creative [on|off] <player>");

    private static string Who(CommandContext c) => c.Source.IsPlayer && !c.Source.Player.IsNone ? NameOf(c.Source.Player) : "the console";

    private static string Tools(CommandContext c, CreativeResult r)
    {
        if (!r.Ok) c.Fail(r.Message);
        return r.Message;
    }

    // Items.Give finishes on a later step: the command says it asked, the player and the log get the outcome.
    private static void Give(CommandContext c, int count, int? level)
    {
        var player = c.Get<Player>("player").Entity;
        var item = c.Get<ItemInfo>("item");
        if (!Creative.IsOn(player)) c.Fail($"{NameOf(player)} is not in creative mode (/creative on {NameOf(player)}).");
        // whatever is refused without asking the game fails the command: after "Giving…" the one who ran it hears no more
        if (CreativeTools.GiveRefusal(player, item.Id, count, level, null, upgrades: 0, gemSlot: false, out _) is { } why) c.Fail(why);
        _ = GiveAndTell(player, item.Id, count, level);
        c.Reply($"Giving {count} x {item.Label} to {NameOf(player)}...");
    }

    private static async Task GiveAndTell(EntityId player, ItemId item, int count, int? level)
    {
        var session = CreativeNet.Session;
        var name = NameOf(player);  // the continuation may run off the tick thread
        CreativeResult r;
        try
        {
            r = await CreativeTools.Give(player, item, count, level);
        }
        catch (Exception e)
        {
            r = new CreativeResult(false, false, e.Message);
        }
        // a refusal that comes after the reply must stand somewhere: the chat line below is lost without a chat or when the
        // world closes first
        if (!r.Ok) RulesRuntime.Log(LogLevel.Warn, $"creative: /creative give {count} x {item} for {name} gave nothing: {r.Message}");
        CreativeNet.Post(() => Tell(player, r.Message), session);
    }

    private static string Run(CommandContext c, EntityId player, bool? on)
    {
        var r = Set(player, on ?? !IsOn(player));
        if (!r.Ok) c.Fail(r.Message);
        return r.Message;
    }
}

/// <summary>What <see cref="Creative.Set"/> did.</summary>
/// <param name="Ok">False when it was refused (Message says why).</param>
/// <param name="On">Whether the player is in creative mode now.</param>
/// <param name="Message">One line for the one who asked.</param>
public sealed record CreativeResult(bool Ok, bool On, string Message) : IKilnResult
{
    // IKilnResult's reason is null when it was done; the message says what happened either way.
    string? IKilnResult.Reason => Ok ? null : Message;
}
