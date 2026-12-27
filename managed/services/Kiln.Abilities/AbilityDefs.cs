// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kiln;

/// <summary>What an ability costs: mana, stamina and special-ability charge (attribute points; the game's own costs
/// come from the same attributes). Paid when the cast starts.</summary>
/// <param name="Mana">Mana points.</param>
/// <param name="Stamina">Stamina points.</param>
/// <param name="Special">Special-ability charge.</param>
public readonly record struct AbilityCost(int Mana = 0, int Stamina = 0, int Special = 0)
{
    /// <summary>No cost.</summary>
    public static readonly AbilityCost None = default;
    /// <summary>A cost of <paramref name="n"/> mana.</summary>
    public static AbilityCost OfMana(int n) => new(Mana: n);
    /// <summary>A cost of <paramref name="n"/> stamina.</summary>
    public static AbilityCost OfStamina(int n) => new(Stamina: n);
    /// <summary>A cost of <paramref name="n"/> special-ability charge.</summary>
    public static AbilityCost OfSpecial(int n) => new(Special: n);
    /// <summary>Adds the costs part by part.</summary>
    public static AbilityCost operator +(AbilityCost a, AbilityCost b) => new(a.Mana + b.Mana, a.Stamina + b.Stamina, a.Special + b.Special);
    /// <summary>True when no part is above 0.</summary>
    public bool IsFree => Mana <= 0 && Stamina <= 0 && Special <= 0;
    /// <summary>"free", or the parts above 0, such as "40 mana, 5 stamina".</summary>
    public override string ToString() => IsFree ? "free" :
        string.Join(", ", new[] { Mana > 0 ? $"{Mana} mana" : null, Stamina > 0 ? $"{Stamina} stamina" : null,
            Special > 0 ? $"{Special} special" : null }.Where(s => s is not null));
}

/// <summary>Where an ability aims.</summary>
public enum AbilityTargeting
{
    /// <summary>The caster (and its position).</summary>
    Self,
    /// <summary>A point <see cref="AbilityDefinition.Range"/> metres in front of the caster (its body yaw).</summary>
    Forward,
    /// <summary>The nearest enemy (an entity with NetworkEnemy) within <see cref="AbilityDefinition.Range"/>; the cast
    /// is refused without one.</summary>
    NearestEnemy,
}

/// <summary>How a cast was started.</summary>
public enum CastOrigin
{
    /// <summary>A key binding on a Kiln client with the mod (kiln:abilities channel).</summary>
    Key,
    /// <summary>The chat command (<c>/cast &lt;ability&gt;</c> or the ability's own command); vanilla clients can use it.</summary>
    Command,
    /// <summary><see cref="Abilities.Cast"/> from mod code (an event, a timer, an NPC).</summary>
    Server,
}

/// <summary>A scripted ability. Register it with <see cref="Abilities.Register"/> on both sides (a side "both" mod):
/// the server casts it, a Kiln client with the mod binds its key.</summary>
public sealed class AbilityDefinition
{
    /// <summary>"&lt;modid&gt;:&lt;name&gt;", e.g. "firenova:fire-nova".</summary>
    public required string Id { get; init; }
    /// <summary>A name for players. Null: <see cref="Id"/> (see <see cref="Name"/>).</summary>
    public string? DisplayName { get; init; }
    /// <summary>A line about the ability; the key's description on the Keys page. Null: <see cref="Name"/> is used
    /// there.</summary>
    public string? Description { get; init; }

    /// <summary>Texts per language: <c>["fr"] = new ItemTexts { Name = "Boule de feu", Description = "…" }</c>, <c>["de"] = …</c> (keys as an item's:
    /// <c>"fr"</c>, <c>"pt-BR"</c>, <c>"*"</c>). Only <see cref="ItemTexts.Name"/> and <see cref="ItemTexts.Description"/> are read, by
    /// <see cref="NameIn"/> and <see cref="DescriptionIn"/>: a player's game shows them in its language (the Keys page, the cooldown line, a refused
    /// cast), and Kiln's chat replies to a cast answer in the caster's (<see cref="Players.LanguageOf"/>). <see cref="DisplayName"/> and
    /// <see cref="Description"/> are the English texts, which every language without its own shows. Since 0.2.0-dev.33.23.</summary>
    public IReadOnlyDictionary<string, ItemTexts>? Texts { get; init; }

    /// <summary>The client's default key ("G", "Shift+F"); null = no key binding. Players remap it in the Kiln menu.</summary>
    public string? DefaultKey { get; init; }

    /// <summary>A chat command that casts it (without the prefix, e.g. "nova"); null = only <c>/cast &lt;id&gt;</c>.</summary>
    public string? ChatCommand { get; init; }

    /// <summary>What the cast costs; default free. Checked, then paid, when the cast starts.</summary>
    public AbilityCost Cost { get; init; }

    /// <summary>Kiln's cooldown per caster (the game has no cooldown system for players).</summary>
    public TimeSpan Cooldown { get; init; }

    /// <summary>Cast lock: the caster cannot start another Kiln ability for this long (it does not lock the game's own
    /// attacks).</summary>
    public TimeSpan CastTime { get; init; }

    /// <summary>An existing action sequence (ActorSequenceResource GUID) the caster plays when the cast starts: its
    /// animation, VFX/SFX and its own timed events (SpawnImpact, PayUsageCost, ability locks), exactly as the game
    /// plays it (<see cref="Abilities.PlaySequence(EntityId, Guid, bool)"/>). Pick one whose own costs and spawns you want; null = none.</summary>
    public Guid? CastSequence { get; init; }

    /// <summary>Where the ability aims. Default <see cref="AbilityTargeting.Self"/>.</summary>
    public AbilityTargeting Targeting { get; init; } = AbilityTargeting.Self;
    /// <summary>Metres: how far ahead <see cref="AbilityTargeting.Forward"/> aims, and how far
    /// <see cref="AbilityTargeting.NearestEnemy"/> looks. Default 20.</summary>
    public double Range { get; init; } = 20;

    /// <summary>Only players may cast it through keys and commands (server code may cast for any actor).</summary>
    public bool PlayersOnly { get; init; } = true;

    /// <summary>An extra check before the cost is paid: return a refusal reason, or null to allow.</summary>
    public Func<AbilityCast, string?>? CanCast { get; init; }

    /// <summary>The effect (server, tick thread). Await <see cref="AbilityCast.At"/> for timing.</summary>
    public required Func<AbilityCast, Task> OnCast { get; init; }

    /// <summary><see cref="DisplayName"/>, or <see cref="Id"/> when it has none.</summary>
    public string Name => DisplayName ?? Id;

    private UiText? _names, _descriptions;

    /// <summary>Its name in a game language (<c>"fr-fr"</c>, <c>"de"</c>: <see cref="Game.Language"/> on a client, <see cref="Players.LanguageOf"/> for
    /// a player on the server): its <see cref="Texts"/> of that language, of its primary language (<c>"pt"</c> for <c>"pt-br"</c>), of <c>"en"</c>, of
    /// <c>"*"</c>, else <see cref="Name"/>. Null or an unknown language: the English one. As an item's texts are chosen. Any thread. Since
    /// 0.2.0-dev.33.23.</summary>
    public string NameIn(string? language) => (_names ??= TextsOf(Name, t => t.Name)).For(language ?? "");

    /// <summary>Its description in a game language, chosen as <see cref="NameIn"/> chooses: its <see cref="Texts"/>, else <see cref="Description"/>.
    /// Null when it has no <see cref="Description"/>: a language's description is read beside the English one, which the other languages show.
    /// Any thread. Since 0.2.0-dev.33.23.</summary>
    public string? DescriptionIn(string? language) => Description is null ? null : (_descriptions ??= TextsOf(Description, t => t.Description)).For(language ?? "");

    private UiText TextsOf(string english, Func<ItemTexts, string?> of)
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["*"] = english };
        foreach (var (language, t) in Texts ?? new Dictionary<string, ItemTexts>())
            if (t is not null && of(t) is { } text && !string.IsNullOrWhiteSpace(text)) all[language] = text;
        return new UiText(all);
    }
}

/// <summary>One cast of an ability (server, tick thread).</summary>
public sealed class AbilityCast
{
    internal AbilityCast(AbilityDefinition ability, EntityId caster, CastOrigin origin, ulong step)
    {
        Ability = ability;
        Caster = caster;
        Origin = origin;
        Step = step;
        StartedMs = Environment.TickCount64;
    }

    /// <summary>The ability being cast.</summary>
    public AbilityDefinition Ability { get; }
    /// <summary>The caster.</summary>
    public EntityId Caster { get; }
    /// <summary>How the cast was started.</summary>
    public CastOrigin Origin { get; }
    /// <summary>The sim step the cast started in.</summary>
    public ulong Step { get; }
    /// <summary>When the cast started, as <c>Environment.TickCount64</c> milliseconds: the time base of
    /// <see cref="At"/>.</summary>
    public long StartedMs { get; }

    /// <summary>The target entity (NearestEnemy: the enemy; Self: the caster; Forward: none).</summary>
    public EntityId Target { get; internal set; }

    /// <summary>The point the ability aims at.</summary>
    public WorldPosition Position { get; internal set; }

    /// <summary>Where the caster stood when the cast started.</summary>
    public WorldPosition CasterPosition { get; internal set; }
    /// <summary>The caster's yaw in degrees when the cast started.</summary>
    public float CasterYaw { get; internal set; }

    /// <summary>Completes on the tick thread once <paramref name="sinceStart"/> has passed since the cast started.</summary>
    public Task At(TimeSpan sinceStart) => AbilityRegistry.Timer(StartedMs + (long)sinceStart.TotalMilliseconds);

    /// <summary>Spawns an impact template bound to the caster (<see cref="Abilities.RunImpact(string, WorldPosition, ImpactOptions)"/>), at
    /// <paramref name="at"/> or the cast's <see cref="Position"/>.</summary>
    [TickThreadOnly]
    public Task<EntityId> Impact(string template, WorldPosition? at = null, ImpactConfigs? configs = null) =>
        Abilities.RunImpact(template, at ?? Position, new ImpactOptions { Root = Caster, Configs = configs, Tag = Ability.Id });

    /// <summary>Plays an existing action sequence on the caster (<see cref="Abilities.PlaySequence(EntityId, Guid, bool)"/>).</summary>
    /// <seealso cref="Abilities.SequenceOf"/>
    [TickThreadOnly]
    public bool PlaySequence(Guid sequence, bool abortCurrent = true) => Abilities.PlaySequence(Caster, sequence, abortCurrent);

    /// <summary>Damages an entity as the caster (kiln.combat: a real engine hit with kill credit).</summary>
    public Task<HitResult> Damage(EntityId target, int amount, DamageOptions? options = null) =>
        Combat.Damage(target, amount, Caster, options);
}

/// <summary>The outcome of a cast request.</summary>
/// <param name="Ok">True when the cast started.</param>
/// <param name="Reason">Why it was refused; null when <paramref name="Ok"/>.</param>
/// <param name="CooldownLeft">A cast: the cooldown now running. A refusal for the cooldown: the time left. Zero
/// otherwise.</param>
/// <param name="Cast">The cast; null when it was refused.</param>
public sealed record CastResult(bool Ok, string? Reason, TimeSpan CooldownLeft, AbilityCast? Cast = null) : IKilnResult
{
    /// <summary>A refusal with a reason, and the cooldown left when that is why.</summary>
    public static CastResult Refused(string reason, TimeSpan cooldown = default) => new(false, reason, cooldown);
}

/// <summary>A registered ability; dispose to take it off (also when the mod unloads).</summary>
public sealed class AbilityHandle : IDisposable
{
    private readonly AbilityRegistry.Entry? _entry;  // null: the handle of a late call, which registered nothing
    internal AbilityHandle(AbilityDefinition d, AbilityRegistry.Entry? entry)
    {
        Definition = d;
        _entry = entry;
    }
    /// <summary>The ability's definition.</summary>
    public AbilityDefinition Definition { get; }
    /// <summary>Takes the ability off: its key binding, HUD line and chat command go with it. After its mod unloaded, only
    /// its own registration goes: never one the next load made under the same id (since 1.0). The handle a late
    /// <see cref="Abilities.Register"/> answered removes nothing.</summary>
    public void Dispose() => AbilityRegistry.Dispose(_entry);
}

/// <summary>A text for a message whose reader takes only so many UTF-8 bytes (a longer one would lose the whole message).</summary>
internal static class WireText
{
    /// <summary><paramref name="text"/> within <paramref name="maxBytes"/> bytes, cut at a character's end and then ending in "...".</summary>
    public static string Cut(string text, int maxBytes)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        int room = maxBytes - 3, end = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > room) break;
            room -= rune.Utf8SequenceLength;
            end += rune.Utf16SequenceLength;
        }
        return text[..end] + "...";
    }
}

/// <summary>Client to server: cast an ability.</summary>
internal sealed record CastRequest(string Ability) : INetMessage<CastRequest>
{
    public void Encode(NetWriter w) => w.String(Ability);
    public static CastRequest Decode(ref NetReader r) => new(r.String(128));
}

/// <summary>Server to client: the outcome (cooldown left in ms).</summary>
internal sealed record CastReply(string Ability, bool Ok, string Reason, int CooldownMs) : INetMessage<CastReply>
{
    public void Encode(NetWriter w) => w.String(Ability).Bool(Ok).String(WireText.Cut(Reason, 256)).Int32(CooldownMs);
    public static CastReply Decode(ref NetReader r) => new(r.String(128), r.Bool(), r.String(256), r.Int32());
}

internal static class AbilityRegistry
{
    internal sealed class Entry
    {
        public required AbilityDefinition Def;
        public required ModContext? Mod;
        public KeyBinding? Key;
        public HudLine? Hud;
        public IDisposable? Command;
        public Action<GameScreen, GameScreen>? Relabel;  // client: the Keys page's text again when the game's language changes (Ui.Screens.Changed)
        public long LocalCooldownUntil;  // client: from the server's reply
    }

    /// <summary>What the Keys page says of an ability's key, in a game language: its description, else its name.</summary>
    internal static string KeyText(AbilityDefinition d, string? language) => d.DescriptionIn(language) ?? d.NameIn(language);

    /// <summary>The game language to relabel in after a screen change (<see cref="Ui.Screens.Changed"/>): the new screen's, when the game's text
    /// language changed with it (its first frame, or the player's setting); null when it did not.</summary>
    internal static string? RelabelFor(GameScreen before, GameScreen now) =>
        before.LanguageId != now.LanguageId ? GameLanguage.KeyOf(now.LanguageId) : null;

    private static readonly ConcurrentDictionary<string, Entry> All = new(StringComparer.OrdinalIgnoreCase);
    // Cooldowns outlive registrations. A reloaded definition can spell the same id differently.
    private static readonly Dictionary<(ActorKey, string), long> Cooldowns = new(
        EqualityComparer<(ActorKey Caster, string Id)>.Create(
            static (a, b) => a.Caster == b.Caster && StringComparer.OrdinalIgnoreCase.Equals(a.Id, b.Id),
            static key => HashCode.Combine(key.Caster, key.Id is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(key.Id))));
    private static readonly Dictionary<ActorKey, long> Locks = new();
    private static readonly List<(long Due, TaskCompletionSource Tcs)> Timers = new();
    private static NetChannel? _channel;
    private static IDisposable? _castCommand;
    private static bool _ticking;

    public static IReadOnlyList<AbilityDefinition> Definitions => All.Values.Select(e => e.Def).ToArray();
    public static AbilityDefinition? Get(string id) => All.TryGetValue(id, out var e) ? e.Def : null;

    public static AbilityHandle Add(AbilityDefinition d, Assembly? calling = null)
    {
        ArgumentNullException.ThrowIfNull(d);
        const string api = "Abilities.Register";
        // a late call registers nothing; the retired instance's own call gets every check it had, then does nothing
        if (!ModContext.TryCallerOrRetired(api, calling, out var mod, d.OnCast)) return new AbilityHandle(d, null);
        if (string.IsNullOrWhiteSpace(d.Id) || !d.Id.Contains(':')) throw new ArgumentException("ability id must be \"<modid>:<name>\"");
        if (mod is { Alive: false } && All.ContainsKey(d.Id)) throw Taken(d.Id);
        var e = new Entry { Def = d, Mod = mod };
        var pair = new KeyValuePair<string, Entry>(d.Id, e);
        if (mod is null)
        {
            if (!All.TryAdd(d.Id, e)) throw Taken(d.Id);
        }
        // a gone mod is refused here, by the watch (its retired instance too, after the checks above)
        else if (!AbilitiesDispatch.Watch(mod) || !mod.TryRegister(() => { if (!All.TryAdd(d.Id, e)) throw Taken(d.Id); }, () => All.TryRemove(pair)))
        {
            ModContext.LateCall(api, mod);
            return new AbilityHandle(d, null);
        }
        EnsureServices();
        // client: key binding + HUD cooldown line (needs Kiln.Ui; a dedicated server has none)
        if (d.DefaultKey is { Length: > 0 } key && Ui.Available)
        {
            e.Key = KeyBindings.Register(d.Id, key, () => RequestCast(d.Id), KeyText(d, Game.Language));
            e.Hud = Hud.Show($"{d.Id}.cooldown", () => HudText(e), HudAnchor.BottomRight);
            if (d.Texts is { Count: > 0 })
            {
                // the game's language is known once its UI drew a frame, and the player may change it: a screen change with another language
                // says so, whatever Kiln's own ui.language is (KilnLanguage.Changed follows the game's language only while that is "auto")
                var binding = e.Key;
                e.Relabel = (before, now) =>
                {
                    if (RelabelFor(before, now) is { } language) binding.Description = KeyText(d, language);
                };
                Ui.Screens.Changed += e.Relabel;
            }
        }
        // the ability's own chat command (server)
        if (d.ChatCommand is { Length: > 0 })
        {
            try
            {
                e.Command = Commands.Register(d.ChatCommand!, ctx => CommandCast(ctx, d.Id), description: $"cast {d.Name}");
            }
            catch (Exception ex)
            {
                mod?.Log.Warn($"abilities: command /{d.ChatCommand} not registered: {ex.Message}");
            }
        }
        // registered off the tick while the mod unloaded: what was made after the unload's cleanup ran goes now
        if (mod is { Gone: true })
        {
            All.TryRemove(pair);
            Release(e);
            ModContext.LateCall(api, mod);
            return new AbilityHandle(d, null);
        }
        mod?.Log.Info($"abilities: {d.Id} registered ({d.Cost}, cooldown {d.Cooldown.TotalSeconds:F1} s{(e.Key is not null ? $", key {e.Key.Key}" : "")})");
        return new AbilityHandle(d, e);
    }

    private static InvalidOperationException Taken(string id) => new($"ability {id} is already registered");

    /// <summary>A handle's dispose: by id, as before, while its mod is loaded; only its own entry once the mod is gone (the id
    /// may be the next load's by then). Null: a late call's handle.</summary>
    internal static void Dispose(Entry? e)
    {
        if (e is null) return;
        if (e.Mod is not { Gone: true }) Remove(e.Def.Id);
        else if (All.TryRemove(new KeyValuePair<string, Entry>(e.Def.Id, e))) Release(e);
    }

    public static void Remove(string id)
    {
        if (All.TryRemove(id, out var e)) Release(e);
    }

    // what an entry holds besides its place in the table, each given back once
    private static void Release(Entry e)
    {
        if (Interlocked.Exchange(ref e.Relabel, null) is { } relabel) Ui.Screens.Changed -= relabel;
        Interlocked.Exchange(ref e.Key, null)?.Dispose();
        Interlocked.Exchange(ref e.Hud, null)?.Dispose();
        Interlocked.Exchange(ref e.Command, null)?.Dispose();
    }

    public static void Retire(ModContext mod)
    {
        foreach (var kv in All)
            if (ReferenceEquals(kv.Value.Mod, mod)) Remove(kv.Key);
    }

    private static string HudText(Entry e)
    {
        var left = e.LocalCooldownUntil - Environment.TickCount64;
        return left > 0 ? KilnText.T("abilities.cooldown", ("ability", e.Def.NameIn(Game.Language)), ("key", e.Key?.Key), ("seconds", left / 1000.0)) : "";
    }

    // ---- services: channel, /cast, tick ----
    private static void EnsureServices()
    {
        if (_channel is not null) return;
        var outer = ModContext.CurrentMod;
        using var noModFlow = ModAttribution.WithoutModFlow();
        ModContext.CurrentMod = null;  // Kiln's own channel and command, not the registering mod's
        try
        {
            if (Network.Available)
                _channel = Network.Channel("kiln:abilities", "1", required: false)
                    .Register<CastRequest>(OnRequest, NetDirection.ToServer)
                    .Register<CastReply>(OnReply, NetDirection.ToClient);
            _castCommand ??= Commands.Register("cast", ctx => CommandCast(ctx, ctx.Count > 0 ? ctx.Args[0] : ""),
                    usage: "<ability>", description: "cast a Kiln ability");
        }
        catch (Exception ex)
        {
            ModLog.Warn($"abilities: channel/command setup: {ex.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
        if (!_ticking)
        {
            _ticking = true;
            AbilitiesDispatch.Tick += OnTick;
            AbilitiesDispatch.Ensure();
        }
    }

    internal static void StartTicking()
    {
        if (_ticking) return;
        _ticking = true;
        AbilitiesDispatch.Tick += OnTick;
    }

    private static void OnRequest(CastRequest m, NetContext ctx)
    {
        var r = CastNow(ctx.Player, m.Ability, CastOrigin.Key);
        ctx.Reply(new CastReply(m.Ability, r.Ok, r.Reason ?? "", (int)r.CooldownLeft.TotalMilliseconds));
    }

    private static void OnReply(CastReply m, NetContext ctx)
    {
        if (All.TryGetValue(m.Ability, out var e))
            e.LocalCooldownUntil = Environment.TickCount64 + Math.Max(0, m.CooldownMs);
        if (!m.Ok) Hud.Toast($"{e?.Def.NameIn(Game.Language) ?? m.Ability}: {m.Reason}", ToastKind.Warning, 2.5);
    }

    internal static void RequestCast(string id)
    {
        if (_channel is null || !_channel.SendToServer(new CastRequest(id)))
            Hud.Toast(Network.ServerHasKiln ? KilnText.T("abilities.server_lacks") : KilnText.T("abilities.not_connected"),
                ToastKind.Warning, 2.5);
    }

    private static void CommandCast(CommandContext ctx, string id)
    {
        var caster = ctx.Source.Player;
        if (!ctx.Source.IsPlayer)
        {
            // the server console casts for the only player in the world (a hosted single-player game), else refuses
            var players = World.Available ? World.Find("PlayerInput") : [];
            if (players.Count != 1)
            {
                ctx.Reply("only players can cast abilities");
                return;
            }
            caster = players[0];
        }
        var r = CastNow(caster, id, CastOrigin.Command);
        ctx.Reply(CastReplyText(Get(id), id, r, Players.LanguageOf(caster)));
    }

    /// <summary>The chat's answer to a cast by command: the ability's name in the caster's game language (<see cref="Players.LanguageOf"/>; null, an older
    /// client or none: English), and what happened.</summary>
    internal static string CastReplyText(AbilityDefinition? d, string id, CastResult r, string? language)
    {
        var name = d?.NameIn(language) ?? id;
        return r.Ok ? $"{name}: cast" : $"{name}: {r.Reason}";
    }

    // ---- casting (server, tick thread) ----
    public static CastResult CastNow(EntityId caster, string id, CastOrigin origin)
    {
        Game.AssertTickThread();
        if (!All.TryGetValue(id, out var e)) return CastResult.Refused($"unknown ability '{id}'");
        var d = e.Def;
        if (e.Mod is { Alive: false }) return CastResult.Refused("unavailable");
        using var admission = ModAttribution.Admit(e.Mod);
        if (admission.Refused) return CastResult.Refused("unavailable");
        if (caster.IsNone) return CastResult.Refused("no caster");
        if (d.PlayersOnly && origin != CastOrigin.Server && !caster.IsPlayer) return CastResult.Refused("players only");
        var now = Environment.TickCount64;
        var actor = ActorKey.Of(caster);
        if (Locks.TryGetValue(actor, out var lockUntil) && lockUntil > now) return CastResult.Refused("busy casting");
        if (Cooldowns.TryGetValue((actor, d.Id), out var cdUntil) && cdUntil > now)
        {
            var left = TimeSpan.FromMilliseconds(cdUntil - now);
            return CastResult.Refused($"cooldown {left.TotalSeconds:F1} s", left);
        }
        var cast = new AbilityCast(d, caster, origin, AbilitiesDispatch.Step);
        var t = World.Transform(caster);
        if (t is null) return CastResult.Refused("the caster has no position");
        cast.CasterPosition = t.Value.Position;
        cast.CasterYaw = (float)t.Value.YawDegrees;
        switch (d.Targeting)
        {
            case AbilityTargeting.Self:
                cast.Target = caster;
                cast.Position = cast.CasterPosition;
                break;
            case AbilityTargeting.Forward:
            {
                var yaw = t.Value.YawDegrees * Math.PI / 180;
                // the game's forward is +Z rotated by yaw about +Y
                cast.Position = cast.CasterPosition with
                {
                    X = cast.CasterPosition.X + Math.Sin(yaw) * d.Range,
                    Z = cast.CasterPosition.Z + Math.Cos(yaw) * d.Range,
                };
                break;
            }
            case AbilityTargeting.NearestEnemy:
            {
                EntityId best = default;
                var bestD = double.MaxValue;
                foreach (var en in World.Find("NetworkEnemy"))
                {
                    if (en == caster) continue;
                    if (World.Position(en) is not { } p) continue;
                    var dist = p.DistanceTo(cast.CasterPosition);
                    if (dist <= d.Range && dist < bestD) (best, bestD) = (en, dist);
                }
                if (best.IsNone) return CastResult.Refused("no target in range");
                cast.Target = best;
                cast.Position = World.Position(best)!.Value;
                break;
            }
        }
        if (d.CanCast is { } check)
        {
            string? why;
            try
            {
                why = RunAs(e.Mod, () => check(cast));
            }
            catch (Exception ex)
            {
                e.Mod?.Log.Error(ex, $"{d.Id}: CanCast threw");
                why = "error";
            }
            if (why is not null) return CastResult.Refused(why);
        }
        var cost = d.Cost;
        if (Events.HasSubscribers<AbilityCastEvent>())
        {
            var ev = Events.Post(new AbilityCastEvent(cast, cost));
            if (ev.Canceled) return CastResult.Refused(ev.Reason);
            cost = ev.Cost;
        }
        // check, then pay
        foreach (var (res, amount) in new[] { (AbilityResource.Mana, cost.Mana), (AbilityResource.Stamina, cost.Stamina),
                     (AbilityResource.SpecialAbility, cost.Special) })
        {
            if (amount <= 0) continue;
            var have = Abilities.Attributes.Get(caster, res);
            if (have is null) return CastResult.Refused($"the caster has no {res}");
            if (have < amount) return CastResult.Refused($"not enough {res.ToString().ToLowerInvariant()} ({have}/{amount})");
        }
        if (cost.Mana > 0) Abilities.Attributes.Add(caster, AbilityResource.Mana, -cost.Mana);
        if (cost.Stamina > 0) Abilities.Attributes.Add(caster, AbilityResource.Stamina, -cost.Stamina);
        if (cost.Special > 0) Abilities.Attributes.Add(caster, AbilityResource.SpecialAbility, -cost.Special);
        if (d.Cooldown > TimeSpan.Zero) Cooldowns[(actor, d.Id)] = now + (long)d.Cooldown.TotalMilliseconds;
        if (d.CastTime > TimeSpan.Zero) Locks[actor] = now + (long)d.CastTime.TotalMilliseconds;
        if (d.CastSequence is { } seq)
        {
            try
            {
                // AbilityCastEvent settled the cast's cost: no SequenceCostEvent for its sequence (0.2.0-dev.33.3)
                if (Abilities.PlayCastSequence(caster, seq) != SequencePlayResult.Started)
                    e.Mod?.Log.Warn($"{d.Id}: cast sequence {seq} not played (no ActorInput, unknown sequence, or refused: kiln.log says why)");
            }
            catch (Exception ex)
            {
                e.Mod?.Log.Warn($"{d.Id}: cast sequence: {ex.Message}");
            }
        }
        if (Events.HasSubscribers<AbilityCastedEvent>()) Events.Post(new AbilityCastedEvent(cast, cost));
        // run the effect as the ability's mod (its scheduler resumes awaits on the tick thread)
        RunAs<object?>(e.Mod, () =>
        {
            Task task;
            try
            {
                task = d.OnCast(cast);
            }
            catch (Exception ex)
            {
                e.Mod?.Log.Error(ex, $"{d.Id}: OnCast threw");
                return null;
            }
            task.ContinueWith(tk => e.Mod?.Log.Error(tk.Exception!, $"{d.Id}: OnCast failed"),
                TaskContinuationOptions.OnlyOnFaulted);
            return null;
        });
        return new CastResult(true, null, d.Cooldown, cast);
    }

    public static TimeSpan CooldownLeft(EntityId caster, string id)
    {
        if (!Cooldowns.TryGetValue((ActorKey.Of(caster), CooldownId(id)), out var until)) return TimeSpan.Zero;
        var left = until - Environment.TickCount64;
        return left > 0 ? TimeSpan.FromMilliseconds(left) : TimeSpan.Zero;
    }

    public static void ResetCooldown(EntityId caster, string id) => Cooldowns.Remove((ActorKey.Of(caster), CooldownId(id)));

    // a cast keeps its cooldown under the registered id; an id is the same in any letter case (All finds it so)
    private static string CooldownId(string id) => All.TryGetValue(id, out var e) ? e.Def.Id : id;

    private static T RunAs<T>(ModContext? mod, Func<T> f)
    {
        var outer = ModAttribution.Capture();
        outer.SwitchToScheduled(mod);
        try
        {
            return f();
        }
        finally
        {
            outer.Restore();
        }
    }

    // ---- timers and the per-step work ----
    public static Task Timer(long dueMs)
    {
        if (dueMs <= Environment.TickCount64) return Task.CompletedTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.None);  // continuations run inline on the tick thread
        lock (Timers) Timers.Add((dueMs, tcs));
        return tcs.Task;
    }

    private static void OnTick(ulong step)
    {
        var now = Environment.TickCount64;
        List<TaskCompletionSource>? due = null;
        lock (Timers)
            for (var i = Timers.Count - 1; i >= 0; i--)
                if (Timers[i].Due <= now)
                {
                    (due ??= new()).Add(Timers[i].Tcs);
                    Timers.RemoveAt(i);
                }
        if (due is not null)
            foreach (var t in due) t.TrySetResult();
        if (step % 250 == 0)
        {
            foreach (var k in Cooldowns.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) Cooldowns.Remove(k);
            foreach (var k in Locks.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) Locks.Remove(k);
        }
    }
}

public static partial class Abilities
{
    /// <summary>Registers a scripted ability (see <see cref="AbilityDefinition"/>). On the server it can be cast by
    /// key (Kiln clients with the mod), by chat command and by <see cref="Cast"/>; on a client it binds its key.
    /// Ends when the mod unloads, also when it was registered from the mod's own thread or after an await. A late call (your
    /// mod has unloaded) registers nothing and answers a handle that removes nothing (since 1.0).</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static AbilityHandle Register(AbilityDefinition definition) => AbilityRegistry.Add(definition, Assembly.GetCallingAssembly());

    /// <summary>Every registered ability.</summary>
    public static IReadOnlyList<AbilityDefinition> Registered => AbilityRegistry.Definitions;

    /// <summary>Casts an ability for <paramref name="caster"/> (a player or any actor with the attributes it costs):
    /// the same checks as a key press (cooldown, cast lock, cost, targeting). Server, tick thread.</summary>
    [TickThreadOnly]
    public static CastResult Cast(EntityId caster, string abilityId, CastOrigin origin = CastOrigin.Server) =>
        AbilityRegistry.CastNow(caster, abilityId, origin);

    /// <summary>The time left on <paramref name="caster"/>'s cooldown for this ability; zero when there is
    /// none.</summary>
    public static TimeSpan CooldownLeft(EntityId caster, string abilityId) => AbilityRegistry.CooldownLeft(caster, abilityId);
    /// <summary>Ends <paramref name="caster"/>'s cooldown for this ability at once.</summary>
    public static void ResetCooldown(EntityId caster, string abilityId) => AbilityRegistry.ResetCooldown(caster, abilityId);
}
