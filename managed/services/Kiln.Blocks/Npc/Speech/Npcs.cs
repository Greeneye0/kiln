// SPDX-License-Identifier: MIT
// Kiln.Npcs: a mod's lines in the game's own speech bubble over a friendly NPC (villagers, craftspeople and their
// assistants: every NPC with dialogue lines). Requested by Marshall (Ryrin) for survival add-ons: a hungry craftsperson
// says so, and stops greeting cheerfully while hungry.
//   Npcs.Say(npc, "I'm starving", TimeSpan.FromSeconds(6));            once, on demand
//   var s = Npcs.Speech(npc); s.Suppress(); / s.Replace("No food, no work."); s.Clear();   while a condition holds
// The host decides (a dedicated server or a hosted world); every Kiln client shows it on channel kiln:npcspeech
// (required: false, so a vanilla client just keeps the game's lines). On a joined client, calls change that player's
// own screen only. The bubble is client data from end to end (docs/re/npc-speech.md): kiln.npcspeech on the client
// hooks the game's bubble, kiln.content's loca hooks answer Kiln's texts. Docs: docs/kiln/services/npc-speech.md.
namespace Kiln;

/// <summary>What speech bubbles and talk menus an entity supports (<see cref="Npcs.SpeechCapabilitiesOf"/>).
/// Since 1.0.</summary>
[Flags]
public enum EntitySpeechCapabilities : byte
{
    /// <summary>Entity does not exist, is a player, or has no body or dialogue support.</summary>
    None = 0,
    /// <summary>Friendly NPC using the game's own speech bubble (<see cref="Npcs.Say(EntityId, string, TimeSpan, SayOptions?)"/>,
    /// <see cref="Npcs.Speech"/>).</summary>
    NativeNpcBubble = 1,
    /// <summary>Friendly NPC using the game's own dialogue menu (<see cref="Npcs.Topics"/>, <see cref="Npcs.MenuLine"/>,
    /// <see cref="Npcs.Farewells"/>).</summary>
    NativeNpcMenu = 2,
    /// <summary>Non-NPC creature or entity using Kiln's overlay speech bubble (<see cref="Npcs.Say(EntityId, string, TimeSpan, SayOptions?)"/>).</summary>
    CreatureBubble = 4,
    /// <summary>Non-NPC creature or entity using Kiln's talk window (<see cref="Npcs.Topics"/>, <see cref="Npcs.MenuLine"/>,
    /// <see cref="Npcs.Farewells"/>).</summary>
    CreatureTalkMenu = 8,
}

/// <summary>The answer to a speech call.</summary>
/// <param name="Ok">True when it was accepted.</param>
/// <param name="Reason">Why not (null when <paramref name="Ok"/>), or, when accepted, a note on where it cannot show
/// (null when nothing to say).</param>
public sealed record SpeechResult(bool Ok, string? Reason) : IKilnResult
{
    // IKilnResult's reason is null when the call was accepted; this record's own Reason keeps the note then.
    string? IKilnResult.Reason => Ok ? null : Reason;

    internal static readonly SpeechResult Yes = new(true, null);
    internal static SpeechResult No(string why) => new(false, why);
    /// <summary>"ok" (with the note), or "refused:" and the reason.</summary>
    public override string ToString() => Ok ? Reason is null ? "ok" : $"ok ({Reason})" : $"refused: {Reason}";
}

/// <summary>How a <see cref="Npcs.Say(EntityId, UiText, TimeSpan, SayOptions?)"/> goes.</summary>
/// <param name="Interrupt">True (the default): it replaces a Say that is still showing over that NPC, also another
/// mod's. False: refused while another mod's Say shows (the calling mod's own is always replaced).</param>
public sealed record SayOptions(bool Interrupt = true);

/// <summary>One mod's override of one NPC's greeting bubble (<see cref="Npcs.Speech"/>; a farewell or the menu line is an
/// <see cref="NpcLines"/>). Several mods can each have one for the same
/// NPC and kind: the highest <see cref="Priority"/> shows, on a tie the most recent <see cref="Suppress"/> or
/// <see cref="Replace(string[])"/>; when it clears, the next one does, else the game's own lines come back. It ends by
/// <see cref="Clear"/>, when the mod unloads, or when the world ends.</summary>
public sealed class NpcSpeech
{
    internal NpcSpeech(EntityId npc, string owner, NpcLineKind kind = NpcLineKind.Greeting, ModContext? mod = null, bool late = false)
    {
        Npc = npc;
        ModId = owner;
        Kind = kind;
        _mod = mod;
        _late = late;
    }

    // The mod instance that made the handle (null: Kiln's) and whether that was a late call: once the mod has unloaded,
    // its handle changes nothing (a timer or a thread of the unloaded mod may still hold it).
    private readonly ModContext? _mod;
    private readonly bool _late;

    private SpeechResult Change(SpeechMode mode, UiText[] lines) =>
        NpcSpeechEngine.ForMod(Kind == NpcLineKind.Greeting ? "Npcs.Speech" : Kind == NpcLineKind.Farewell ? "Npcs.Farewells" : "Npcs.MenuLine",
            _mod, _late, () => NpcSpeechEngine.Set(Npc, ModId, Kind, mode, lines, Priority, Pick),
            () => NpcSpeechEngine.Set(Npc, ModId, Kind, SpeechMode.Game, [], Priority, Pick));

    /// <summary>The NPC.</summary>
    public EntityId Npc { get; }

    /// <summary>The mod this override belongs to ("kiln" outside a mod).</summary>
    public string ModId { get; }

    /// <summary>Which line it is for: the bubble's greeting, the menu's farewell or the menu's own line. Since
    /// 0.2.0-dev.32.</summary>
    public NpcLineKind Kind { get; }

    /// <summary>What this override does now (<see cref="SpeechMode.Game"/> when it is clear). Any thread.</summary>
    public SpeechMode Mode => NpcSpeechEngine.Book.ModeOf(NpcSpeechEngine.Layer, Npc.Value, ModId, Kind);

    /// <summary>Its rank against other mods' overrides of the same NPC (higher wins). Set it before
    /// <see cref="Suppress"/> or <see cref="Replace(string[])"/>; a change counts at the next of those.</summary>
    public int Priority { get; set; }

    /// <summary>How <see cref="Replace(string[])"/> picks among its lines each time the NPC greets (says farewell, opens
    /// its menu): <see cref="SpeechPick.Random"/> (the default), <see cref="SpeechPick.InOrder"/>,
    /// <see cref="SpeechPick.Seeded"/> or the host's own <see cref="SpeechPick.By"/>. Set it before Replace; a change
    /// counts at the next Replace. Since 0.2.0-dev.32.</summary>
    public SpeechPick Pick
    {
        get => _pick;
        set => _pick = value ?? throw new ArgumentNullException(nameof(value));
    }

    private SpeechPick _pick = SpeechPick.Random;

    /// <summary>No greeting bubble while this override is on, and no greeting voice-over (a player who presses E still
    /// gets the NPC's menu). Greetings only: farewells and the menu line are <see cref="NpcLines"/>, which have none.
    /// Any thread.</summary>
    public SpeechResult Suppress() => Kind == NpcLineKind.Greeting
        ? Change(SpeechMode.Suppress, [])
        : SpeechResult.No($"a {(Kind == NpcLineKind.Farewell ? "farewell" : "menu line")} cannot be suppressed: Replace it, or Clear for the game's");

    /// <summary>The NPC shows one of these lines instead of its own (a new pick each time it greets, as
    /// <see cref="Pick"/> says), with no voice-over. 1 to 32 lines of up to 200 characters, the same in every language.
    /// Any thread.</summary>
    /// <exception cref="ArgumentException">No line, more than 32, or an empty or too long one.</exception>
    public SpeechResult Replace(params string[] lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return Replace(lines.Select(l => new UiText(l ?? "")));
    }

    /// <summary>As <see cref="Replace(string[])"/>, with a text per language for each line
    /// (<c>UiText.Of(("en", "..."), ("de", "..."))</c>). A line's languages travel together: up to 2048 bytes of UTF-8
    /// in all (about three languages of 200 characters).</summary>
    /// <exception cref="ArgumentException">No line, more than 32, or an empty or too long one (a text over 200
    /// characters, or the languages of a line over 2048 bytes together).</exception>
    public SpeechResult Replace(IEnumerable<UiText> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var all = lines.ToArray();
        if (all.Length == 0 || all.Length > SpeechText.MaxLines)
            throw new ArgumentException($"Replace takes 1 to {SpeechText.MaxLines} lines, not {all.Length}", nameof(lines));
        for (var i = 0; i < all.Length; i++)
            if (SpeechText.Problem(all[i]) is { } p) throw new ArgumentException($"line {i}: {p}", nameof(lines));
        return Change(SpeechMode.Replace, all);
    }

    /// <summary>Ends this override: the next mod's shows, else the game's own lines. Any thread.</summary>
    public void Clear() => Change(SpeechMode.Game, []);

    /// <summary>Asks a <see cref="SpeechPick.By"/> callback again for every player now (its condition changed), instead
    /// of at each player's next greeting. Nothing for the other picks. Any thread; the callback runs on the tick thread.
    /// Since 0.2.0-dev.32.</summary>
    /// <example><code>
    /// hungry = false;                 // the condition the SpeechPick.By callback reads
    /// Npcs.MenuLine(npc).Refresh();   // every player's next menu line is chosen again now
    /// </code></example>
    public void Refresh() => NpcSpeechEngine.Refresh(Npc.Value, Kind);

    /// <summary>The NPC, the mod, the kind and the mode.</summary>
    public override string ToString() => $"{(Kind == NpcLineKind.Greeting ? "speech" : Kind == NpcLineKind.Farewell ? "farewell" : "menu line")} of {Npc} by {ModId}: {Mode}";
}

/// <summary>One mod's override of one NPC's farewell (<see cref="Npcs.Farewells"/>) or menu line
/// (<see cref="Npcs.MenuLine"/>): its lines replace the game's, or <see cref="Clear"/> gives them back. Unlike a greeting
/// (<see cref="NpcSpeech"/>), these lines cannot be suppressed: the menu's speech box shows a line or the game's, so the
/// type has no Suppress. Several mods' overrides rank as <see cref="NpcSpeech"/>'s do. Since 0.2.0-dev.32.</summary>
public sealed class NpcLines
{
    private readonly NpcSpeech _speech;
    internal NpcLines(EntityId npc, string owner, NpcLineKind kind, ModContext? mod = null, bool late = false) =>
        _speech = new NpcSpeech(npc, owner, kind, mod, late);

    /// <summary>The NPC.</summary>
    public EntityId Npc => _speech.Npc;

    /// <summary>The mod this override belongs to ("kiln" outside a mod).</summary>
    public string ModId => _speech.ModId;

    /// <summary>Which line it is for: <see cref="NpcLineKind.Farewell"/> or <see cref="NpcLineKind.MenuLine"/>.</summary>
    public NpcLineKind Kind => _speech.Kind;

    /// <summary>What this override does now (<see cref="SpeechMode.Game"/> when it is clear). Any thread.</summary>
    public SpeechMode Mode => _speech.Mode;

    /// <summary>Its rank against other mods' overrides of the same NPC and line (higher wins). Set it before
    /// <see cref="Replace(string[])"/>; a change counts at the next Replace.</summary>
    public int Priority { get => _speech.Priority; set => _speech.Priority = value; }

    /// <summary>How <see cref="Replace(string[])"/> picks among its lines each time (as <see cref="NpcSpeech.Pick"/>).</summary>
    public SpeechPick Pick { get => _speech.Pick; set => _speech.Pick = value; }

    /// <summary>The NPC shows one of these lines instead of the game's (1 to 32 lines of up to 200 characters, the same in
    /// every language). Any thread.</summary>
    /// <exception cref="ArgumentException">No line, more than 32, or an empty or too long one.</exception>
    public SpeechResult Replace(params string[] lines) => _speech.Replace(lines);

    /// <summary>As <see cref="Replace(string[])"/>, with a text per language for each line.</summary>
    /// <exception cref="ArgumentException">No line, more than 32, or an empty or too long one.</exception>
    public SpeechResult Replace(IEnumerable<UiText> lines) => _speech.Replace(lines);

    /// <summary>Ends this override: the next mod's shows, else the game's own line. Any thread.</summary>
    public void Clear() => _speech.Clear();

    /// <summary>Asks a <see cref="SpeechPick.By"/> callback again for every player now. Any thread.</summary>
    public void Refresh() => _speech.Refresh();

    /// <summary>The NPC, the mod, the kind and the mode.</summary>
    public override string ToString() => _speech.ToString();
}

/// <summary>Friendly NPCs' speech: a mod's own lines in the game's bubble over a villager, craftsperson or assistant, and, since
/// 0.2.0-dev.32, in the NPC's dialogue menu: a farewell, the NPC's own line when the menu opens, a reply to a player, and the mod's
/// topics on the NPC's talk page. The host decides; every Kiln client shows it; vanilla clients keep the game's lines.</summary>
/// <remarks>
/// <para>Any thread. Every call names an NPC by its entity (<see cref="CanSpeak"/> tells whether it can speak). What a mod sets is
/// the mod's own: several mods can each have an override for one NPC, the highest <see cref="NpcSpeech.Priority"/> shows, and
/// Kiln ends a mod's overrides, Says and topics when it unloads or the world ends.</para>
/// <para>Where it shows: the host (a dedicated server, or the player who hosts) holds the state and sends it to every Kiln client;
/// a client without Kiln, or an older one, keeps the game's lines (each member says which capability it needs:
/// <c>npcspeech.farewell</c>, <c>npcspeech.menu_line</c>, <c>npcspeech.topics</c>, since 0.2.0-dev.32.3 <c>npcspeech.close</c>).</para>
/// </remarks>
/// <example><code>
/// Npcs.Say(npc, new UiText("I'm starving..."), TimeSpan.FromSeconds(8));               // once, over its head
/// Npcs.Speech(npc).Replace("No food, no work.", "Is there nothing to eat around here?"); // its greetings, until cleared
/// Npcs.Farewells(npc).Replace("Come back with something to eat.");                      // its farewell in the menu
/// Npcs.Topics(npc).Add(new NpcTopic("feed", "Here, have some bread.") { Reply = new UiText("Bread! Bless you.") });
/// </code></example>
/// <seealso cref="NpcSpeech"/>
/// <seealso cref="NpcTopics"/>
/// <seealso href="https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/modding/npc-dialogue.md">NPC dialogue: the modder's guide</seealso>
/// <seealso href="https://github.com/Kiln-Team/kiln/blob/main/docs/kiln/services/npc-speech.md">NPC speech service</seealso>
public static class Npcs
{
    /// <summary>The shortest and longest <see cref="Say(EntityId, UiText, TimeSpan, SayOptions?)"/>.</summary>
    public static readonly TimeSpan MinSay = TimeSpan.FromMilliseconds(500), MaxSay = TimeSpan.FromSeconds(60);

    /// <summary>This game shows Kiln's speech in its own bubbles (a game client whose kiln.npcspeech found the bubble on
    /// this build: capability <c>npcspeech.bubble</c>). A dedicated server has no bubbles of its own and answers false;
    /// it still sends what mods decide to its Kiln clients. Not a guard for the calls: <see cref="Say(EntityId, UiText,
    /// TimeSpan, SayOptions?)"/>, <see cref="Speech"/> and its members work on every side (a server mod that skipped
    /// them here would send nothing). Any thread.</summary>
    public static bool Available => SpeechNative.Loaded && Capabilities.Is(SpeechNative.BubbleCapability);

    /// <summary>Shows <paramref name="text"/> in the NPC's speech bubble for <paramref name="duration"/> (0.5 s to 60 s),
    /// with no voice-over, also when the NPC is not the player's target: every Kiln player near the NPC sees it. It shows
    /// over any <see cref="Speech"/> override; a new Say of the same NPC replaces it. The same text in every language.
    /// Any thread.</summary>
    /// <exception cref="ArgumentException"><paramref name="npc"/> is None, the duration is out of range, or the text is
    /// empty or longer than 200 characters.</exception>
    public static SpeechResult Say(EntityId npc, string text, TimeSpan duration, SayOptions? options = null) =>
        Say(npc, new UiText(text ?? ""), duration, options);

    /// <summary>As <see cref="Say(EntityId, string, TimeSpan, SayOptions?)"/>, with a text per language
    /// (<c>UiText.Of(("en", "I'm starving"), ("de", "Ich verhungere"))</c>).</summary>
    /// <exception cref="ArgumentException"><paramref name="npc"/> is None, the duration is out of range, or a text is
    /// empty or longer than 200 characters, or its languages are over 2048 bytes of UTF-8 together (about three
    /// languages of 200 characters).</exception>
    public static SpeechResult Say(EntityId npc, UiText text, TimeSpan duration, SayOptions? options = null)
    {
        if (npc.IsNone) throw new ArgumentException("no NPC (EntityId.None)", nameof(npc));
        if (duration < MinSay || duration > MaxSay)
            throw new ArgumentException($"a Say lasts {MinSay.TotalSeconds} to {MaxSay.TotalSeconds} s, not {duration.TotalSeconds} s", nameof(duration));
        if (SpeechText.Problem(text) is { } p) throw new ArgumentException(p, nameof(text));
        var owner = NpcSpeechEngine.Owner("Npcs.Say", out var mod, out var late);
        return NpcSpeechEngine.ForMod("Npcs.Say", mod, late, () => NpcSpeechEngine.Say(npc, owner, text, duration, options ?? new SayOptions()),
            () => NpcSpeechEngine.StopSay(npc, owner));
    }

    /// <summary>Ends the calling mod's Say over the NPC before its time (another mod's Say stays). Any thread.</summary>
    public static void StopSaying(EntityId npc)
    {
        var owner = NpcSpeechEngine.Owner("Npcs.StopSaying", out _, out var late);
        if (!late) NpcSpeechEngine.StopSay(npc, owner);
    }

    /// <summary>The calling mod's override of the NPC's greeting bubble (a new handle each call; they all name the same
    /// override). Any thread.</summary>
    /// <exception cref="ArgumentException"><paramref name="npc"/> is None.</exception>
    public static NpcSpeech Speech(EntityId npc)
    {
        if (npc.IsNone) throw new ArgumentException("no NPC (EntityId.None)", nameof(npc));
        NpcSpeechEngine.Start();
        var owner = NpcSpeechEngine.Owner("Npcs.Speech", out var mod, out var late);
        return new NpcSpeech(npc, owner, NpcLineKind.Greeting, mod, late);
    }

    /// <summary>The calling mod's override of the NPC's farewell: the line in the dialogue menu's speech box when a
    /// player leaves the NPC's menu (the game's own: "See you soon!", "Farewell!"). <see cref="NpcLines.Replace(string[])"/>
    /// with its <see cref="NpcLines.Pick"/>, or <see cref="NpcLines.Clear"/> for the game's; farewells have no
    /// voice-over. Kiln clients since 0.2.0-dev.32 (capability <c>npcspeech.farewell</c>); a vanilla or older client keeps
    /// the game's. Any thread. Since 0.2.0-dev.32.</summary>
    /// <param name="npc">The NPC (a villager, craftsperson or other friendly NPC: <see cref="CanSpeak"/>).</param>
    /// <returns>The calling mod's farewell override of that NPC; nothing changes until you call
    /// <see cref="NpcLines.Replace(string[])"/> on it.</returns>
    /// <exception cref="ArgumentException"><paramref name="npc"/> is None.</exception>
    /// <example><code>
    /// NpcLines farewell = Npcs.Farewells(npc);
    /// farewell.Replace("Come back with something to eat.", "Don't forget me, Flameborn.");   // a new one at random each time
    /// // later: farewell.Clear();   // the game's lines again
    /// </code></example>
    /// <seealso cref="MenuLine"/>
    /// <seealso cref="Speech"/>
    public static NpcLines Farewells(EntityId npc)
    {
        if (npc.IsNone) throw new ArgumentException("no NPC (EntityId.None)", nameof(npc));
        NpcSpeechEngine.Start();
        var owner = NpcSpeechEngine.Owner("Npcs.Farewells", out var mod, out var late);
        return new NpcLines(npc, owner, NpcLineKind.Farewell, mod, late);
    }

    /// <summary>The calling mod's override of the NPC's own line in its dialogue menu: the speech box's text when a
    /// player opens the menu (E). The game shows none there (the Flame altar's NPC aside); with this, the NPC says your
    /// line first, then the player gets its topics (none: the menu ends when the line is dismissed), and a craftsperson
    /// opens the menu instead of going straight to crafting. <see cref="NpcLines.Replace(string[])"/> with its
    /// <see cref="NpcLines.Pick"/> (a <see cref="SpeechPick.By"/> callback is the condition per player: -1 = no line for
    /// that player), or <see cref="NpcLines.Clear"/>. Kiln clients since 0.2.0-dev.32 (capability
    /// <c>npcspeech.menu_line</c>). Any thread. Since 0.2.0-dev.32.</summary>
    /// <param name="npc">The NPC.</param>
    /// <returns>The calling mod's menu-line override of that NPC.</returns>
    /// <exception cref="ArgumentException"><paramref name="npc"/> is None.</exception>
    /// <example><code>
    /// NpcLines plea = Npcs.MenuLine(npc);
    /// plea.Pick = SpeechPick.By(ctx =&gt; ctx.Opens == 0 ? 0 : 1);   // the long line the first time each player opens the menu
    /// plea.Replace("Please, Flameborn, I haven't eaten in days.", "Still nothing to eat?");
    /// </code></example>
    /// <seealso cref="Topics"/>
    /// <seealso cref="NpcLines.Pick"/>
    public static NpcLines MenuLine(EntityId npc)
    {
        if (npc.IsNone) throw new ArgumentException("no NPC (EntityId.None)", nameof(npc));
        NpcSpeechEngine.Start();
        var owner = NpcSpeechEngine.Owner("Npcs.MenuLine", out var mod, out var late);
        return new NpcLines(npc, owner, NpcLineKind.MenuLine, mod, late);
    }

    /// <summary>Shows <paramref name="text"/> in the speech box of <paramref name="player"/>'s dialogue menu with the
    /// NPC: now if it is open, else when the player opens it within 5 seconds; once. The same text in every language.
    /// On the host: the host's own player, or a joined player whose Kiln has it (0.2.0-dev.32 or later); on a joined
    /// client: this game's own player only. Any thread. Since 0.2.0-dev.32.</summary>
    /// <param name="npc">The NPC the player is talking with.</param>
    /// <param name="player">The player whose menu shows it.</param>
    /// <param name="text">The text: 1 to 200 characters, the same in every language.</param>
    /// <returns>Ok when it was handed on (its <see cref="SpeechResult.Reason"/> may add a note); else why not.</returns>
    /// <exception cref="ArgumentException">The NPC or the player is None, or the text is empty or longer than 200
    /// characters.</exception>
    /// <example><code>
    /// Npcs.MenuSay(npc, player.Entity.Id, "That will be three coins.");   // player: a PlayerRef; the call takes its entity id
    /// </code></example>
    /// <seealso cref="NpcTopicContext.Reply(string)"/>
    public static SpeechResult MenuSay(EntityId npc, EntityId player, string text) => MenuSay(npc, player, new UiText(text ?? ""));

    /// <summary>As <see cref="MenuSay(EntityId, EntityId, string)"/>, with a text per language.</summary>
    /// <param name="npc">The NPC the player is talking with.</param>
    /// <param name="player">The player whose menu shows it.</param>
    /// <param name="text">The text, per language.</param>
    /// <returns>As <see cref="MenuSay(EntityId, EntityId, string)"/>.</returns>
    /// <exception cref="ArgumentException">The NPC or the player is None, or a text is empty or too long.</exception>
    public static SpeechResult MenuSay(EntityId npc, EntityId player, UiText text)
    {
        if (npc.IsNone) throw new ArgumentException("no NPC (EntityId.None)", nameof(npc));
        if (player.IsNone) throw new ArgumentException("no player (EntityId.None)", nameof(player));
        if (SpeechText.Problem(text) is { } p) throw new ArgumentException(p, nameof(text));
        return NpcSpeechEngine.MenuSay(npc, player, text);
    }

    /// <summary>The calling mod's topics on the NPC's talk page in the game's dialogue menu: rows after the NPC's own
    /// (never removed), so a villager without topics of its own (Ramone) gets a page. A pick shows the topic's
    /// <see cref="NpcTopic.Reply"/> and runs its <see cref="NpcTopic.OnPick"/> on the host for that player. Kiln clients
    /// since 0.2.0-dev.32 (capability <c>npcspeech.topics</c>); a vanilla or older client sees the game's page. Any
    /// thread. Since 0.2.0-dev.32.</summary>
    /// <param name="npc">The NPC whose talk page to add rows to.</param>
    /// <returns>The calling mod's topics of that NPC (an empty list until you <see cref="NpcTopics.Set"/> some).</returns>
    /// <exception cref="ArgumentException"><paramref name="npc"/> is None.</exception>
    /// <example><code>
    /// Npcs.Topics(npc).Set(new NpcTopic("rumor", "Heard any rumors?")
    /// {
    ///     Reply = new UiText("They say the Vukah are restless in the north."),
    ///     OnPick = ctx =&gt; Log.Info($"{ctx.Player} asked {ctx.Npc} for rumors"),
    /// });
    /// </code></example>
    /// <seealso cref="NpcTopic"/>
    /// <seealso cref="NpcTopics"/>
    public static NpcTopics Topics(EntityId npc)
    {
        if (npc.IsNone) throw new ArgumentException("no NPC (EntityId.None)", nameof(npc));
        NpcSpeechEngine.Start();
        var owner = NpcSpeechEngine.Owner("Npcs.Topics", out var mod, out var late);
        return new NpcTopics(npc, owner, mod, late);
    }

    /// <summary>What the NPC's greeting bubble does now, from every mod's overrides (a Say aside). Any thread.</summary>
    public static SpeechMode SpeechOf(EntityId npc) => NpcSpeechEngine.Book.Effective(npc.Value, NpcSpeechEngine.Clock()).Mode;

    /// <summary>True when a Say is showing over the NPC now. Any thread.</summary>
    public static bool IsSaying(EntityId npc) => NpcSpeechEngine.Book.Effective(npc.Value, NpcSpeechEngine.Clock()).Say is not null;

    /// <summary>The entity is a friendly NPC with dialogue lines, the kind that has a speech bubble (a villager, a
    /// craftsperson, an assistant): it has the game's <c>DynamicNpcState</c> (server) or <c>DynamicNpcDialog</c>
    /// (client). Tick thread.</summary>
    [TickThreadOnly]
    public static bool CanSpeak(EntityId npc) => !npc.IsNone && (World.Has(npc, "DynamicNpcState") || World.Has(npc, "DynamicNpcDialog"));

    /// <summary>Test seam for <see cref="SpeechCapabilitiesOf"/>.</summary>
    internal static Func<EntityId, EntitySpeechCapabilities>? CapabilitiesHook;

    /// <summary>Pure snapshot of the entity facts that decide creature bubble vs calm creature talk eligibility.</summary>
    internal readonly record struct CreatureTalkProbe(
        bool Exists,
        bool IsPlayer,
        bool HasTransform,
        bool IsDead,
        bool IsLootOrCorpse,
        bool IsFarmAnimal,
        bool IsTameableWild,
        bool IsPet,
        bool IsRidden,
        bool HasOtherOffer,
        Faction Faction,
        EnemyState EnemyState,
        bool HasCombatTarget,
        bool CombatDisabled);

    internal static bool IsHostileFaction(Faction f) =>
        f is not (Faction.None or Faction.Environment or Faction.Player or Faction.AutomatedPlayer or Faction.PlayerAlly
            or Faction.FarmAnimal or Faction.Wildlife);

    /// <summary>Evaluates creature speech capabilities from probed entity state (pure, unit-tested).</summary>
    internal static EntitySpeechCapabilities SpeechCapabilitiesForProbe(CreatureTalkProbe p)
    {
        if (!p.Exists || p.IsPlayer || !p.HasTransform || p.IsDead || p.IsLootOrCorpse)
            return EntitySpeechCapabilities.None;

        var hostile = p.EnemyState is EnemyState.Combat or EnemyState.Dead ||
                      p.HasCombatTarget ||
                      (IsHostileFaction(p.Faction) && !p.CombatDisabled);
        var blocked = hostile || p.IsFarmAnimal || p.IsTameableWild || p.IsPet || p.IsRidden || p.HasOtherOffer;

        return blocked
            ? EntitySpeechCapabilities.CreatureBubble
            : EntitySpeechCapabilities.CreatureBubble | EntitySpeechCapabilities.CreatureTalkMenu;
    }

    private static CreatureTalkProbe ProbeCreature(EntityId entity)
    {
        if (!World.Exists(entity)) return default;
        var isPlayer = entity.IsPlayer || World.Has(entity, "Player") || World.Has(entity, "ClientPlayer") ||
                       World.Has(entity, "LocalPlayer") || World.Has(entity, "PlayerInput");
        var hasTransform = World.Has(entity, "CurrentTransform") || World.Has(entity, "RenderTransform");
        if (isPlayer || !hasTransform)
            return new CreatureTalkProbe(true, isPlayer, hasTransform, false, false, false, false, false, false, false,
                Faction.None, EnemyState.Invalid, false, false);

        var isLootOrCorpse = World.Has(entity, "DestroyOnLoot") || World.Has(entity, "InventoryEmptyState");
        var isFarmAnimal = World.Has(entity, "DynamicAnimal");
        var isDead = false;
        var isTameableWild = false;
        var isPet = false;
        var isRidden = false;
        var hasOtherOffer = false;
        var faction = Faction.None;
        var enemyState = EnemyState.Invalid;
        var hasTarget = false;
        var combatDisabled = false;

        if (Lifecycle.IsServerRunning)
        {
            try
            {
                if (Combat.Available && Combat.TryGetHealth(entity, out var health))
                    isDead = health.Dead || (health.HasActor && health.Current <= 0);
            }
            catch (Exception) { }

            try
            {
                if (Creatures.Available)
                {
                    var c = Creatures.Of(entity);
                    if (c.Inspect() is { } info)
                    {
                        faction = info.Faction;
                        enemyState = info.State;
                        hasTarget = !info.Target.IsNone;
                        if (enemyState == EnemyState.Dead) isDead = true;
                    }
                    else
                    {
                        faction = c.Faction;
                    }
                    try
                    {
                        if ((c.Features.Disabled & EnemyFeatures.Combat) != 0) combatDisabled = true;
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }

            try
            {
                if (NativeTaming.Available && NativeTaming.Read(entity) is { Tameable: true })
                    isTameableWild = true;
            }
            catch (Exception) { }

            try { isPet = PetsRuntime.IsPetBody(entity); }
            catch (Exception) { }

            try { isRidden = RideSeats.IsBodyRidden(entity); }
            catch (Exception) { }

            try
            {
                var isOurOffer = Offers.IsKilnOfferActive(entity.Value);
                hasOtherOffer = Offers.HasOtherOffer(entity.Value, null) ||
                                (!isOurOffer && World.Has(entity, "InteractionOfferRuntime"));
            }
            catch (Exception) { }
        }

        return new CreatureTalkProbe(true, isPlayer, hasTransform, isDead, isLootOrCorpse, isFarmAnimal,
            isTameableWild, isPet, isRidden, hasOtherOffer, faction, enemyState, hasTarget, combatDisabled);
    }

    /// <summary>Reports which speech bubbles and talk menus <paramref name="entity"/> supports: friendly NPCs
    /// (matching <see cref="CanSpeak"/>) return <see cref="EntitySpeechCapabilities.NativeNpcBubble"/> and
    /// <see cref="EntitySpeechCapabilities.NativeNpcMenu"/>; living non-player creatures return
    /// <see cref="EntitySpeechCapabilities.CreatureBubble"/>, plus <see cref="EntitySpeechCapabilities.CreatureTalkMenu"/>
    /// only when calm, alive, not a farm/tameable animal, pet, or ridden mount, and carrying no game or other-mod offer.
    /// Tick thread. Since 1.0.</summary>
    [TickThreadOnly]
    public static EntitySpeechCapabilities SpeechCapabilitiesOf(EntityId entity)
    {
        if (CapabilitiesHook is { } hook) return hook(entity);
        if (entity.IsNone) return EntitySpeechCapabilities.None;
        if (CanSpeak(entity)) return EntitySpeechCapabilities.NativeNpcBubble | EntitySpeechCapabilities.NativeNpcMenu;
        return SpeechCapabilitiesForProbe(ProbeCreature(entity));
    }
}
